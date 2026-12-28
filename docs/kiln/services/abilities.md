# kiln.abilities

Scripted abilities, per-cast tweaks of the game's own spells and attacks, Kiln natives for Impact programs, runtime
registration of new Impact programs, and playing the game's action sequences on any actor. Evidence:
[docs/re/abilities.md](../../re/abilities.md). Tools side of programs:
[docs/kiln/modding/impact.md](../modding/impact.md) (`tools/impact`).

| Layer | Path |
|---|---|
| C table | `native/core/abi/services/kiln_abilities.h` (`kiln.abilities` v1) |
| Native | `native/services/abilities/` → `kiln/services/kiln-abilities.dll` |
| Symbols | `sigdb/symbols/server.d/abilities.json` (features `abilities.natives`, `.programs`, `.instances`, `.attributes`, `.sequences`); resolves unchanged on the client (no `client.d` overlay needed) |
| Managed | `managed/services/Kiln.Abilities/` → `kiln/host/Kiln.Abilities.dll` (static class `Kiln.Abilities` + events) |
| Test | `mods/tests/abilities-test/` (83 PASS and one known FAIL, the bow shot, which `PlaySequence` refuses because its event consumes the used item; player-free; on a client, or with `kiln/data/abilities-test/session-only`, it only registers the `/abt` session commands) |
| Item use | `Abilities.UseItem` (0.2.0-dev.30.3): `native/services/abilities/item_use.h`, tests `native/services/abilities/tests/item_use_test.cpp`, `managed/tests/Kiln.Abilities.Tests/ItemUseTests.cs`, lab steps in `mods/tests/playerstate-test` |
| Sample | `mods/samples/FireNova/` (side both: a keybind ability + a per-cast tweak of the game's Fireball) |

Since 0.2.0-dev.32.16, sequence-state reads and held-sequence actor writes resolve their field paths through
`kiln.types`. A missing playback field refuses only the hold flag, not ordinary sequence triggers or other abilities.
A missing runtime call-index field refuses only the state read: the hold does not read that field. Kiln logs the
specific part that is unavailable instead of using compiled actor offsets. The resource event parser is unchanged.

## What the game does (one paragraph)
Every spell, weapon attack, perk, buff and enemy attack is data plus one VM: an **action sequence** (timed events:
animation state, VFX/SFX, SpawnImpact/SpawnEntity, PayUsageCost, ability locks) spawns entities from **templates**
whose `ecs::Impact` component runs an **Impact program** (u32 bytecode, 30 opcodes) that calls **natives**
(applyDamage, applyBuff, spawnEntity, ... 107 of them). Programs read **config values** (Damage, AttackMod, NoiseRange,
SpawnTemplate, BuffType, ...) that the game copies into a new instance from the template, the sequence event, the
used item, the buff or the skill node. All of it runs on the server; clients only see the results (entities by
template GUID, hits, buffs, replicated sequence ids). So everything below works with **vanilla clients**, except the
key binding of a scripted ability, which needs Kiln and the mod on the caster's client (chat commands and server-side
triggers do not).

## C# quick start

Reference it like every service: `<ProjectReference Include=".../managed/services/Kiln.Abilities/Kiln.Abilities.csproj"
Private="false" ExcludeAssets="runtime" />`. Everything runs on the tick thread unless a section says "job thread".

```csharp
using Kiln;

// 1. A scripted ability (a side "both" mod registers it on both sides; the server casts, a Kiln client binds G)
Abilities.Register(new AbilityDefinition
{
    Id = "firenova:fire-nova", DisplayName = "Fire Nova", DefaultKey = "G", ChatCommand = "nova",
    Cost = AbilityCost.OfMana(40), Cooldown = TimeSpan.FromSeconds(5), CastTime = TimeSpan.FromSeconds(0.5),
    Targeting = AbilityTargeting.Self,            // Self | Forward (Range m ahead) | NearestEnemy (within Range)
    CastSequence = null,                          // optional: an ActorSequenceResource GUID the caster plays
    OnCast = async cast =>                        // server, tick thread
    {
        // root = caster; a Kiln impact has no used item, so give it its own damage (else it hits for 0)
        await cast.Impact("Explosion_Player_Spell_Fireball_1", cast.CasterPosition,
            new ImpactConfigs { ["Damage1"] = DamageSetup.FireOnly(10f) });
        await cast.At(TimeSpan.FromSeconds(0.3));                                          // timed effects
        await cast.Impact("Explosion_Player_Spell_Fireball_1", cast.Position,
            new ImpactConfigs { ["AttackMod"] = 1.5f, ["NoiseRange"] = 40f });              // chosen configs
    },
});
CastResult r = Abilities.Cast(npcOrPlayer, "firenova:fire-nova");   // server-side trigger (any actor with the cost)

// 2. A per-cast tweak of the game's own Fireball (before the explosion's first run)
Abilities.HoldPrograms(0x7a120ee8);               // only this program waits for the handlers (see "holds")
[Subscribe] void OnImpact(ImpactStartingEvent e)
{
    if (e.RootIsPlayer && e.TemplateName?.StartsWith("Explosion_Player_Spell_Fireball") == true && IsNight())
        e.Scale("AttackMod", 2f);                 // or e.Set("NoiseRange", 40f), e.Cancel()
}

// 3. Run existing impacts and programs with chosen configs, bound to a caster
EntityId boom = await Abilities.RunImpact("Explosion_Player_Spell_Fireball_1", pos,
    new ImpactOptions { Root = caster, Configs = new() { ["Damage1"] = DamageSetup.IceOnly(1f) } });
EntityId p = await Abilities.RunProgram(myProgramGuid, pos, new ImpactOptions { Root = caster });

// 4. Play an existing action sequence (animation + its own timed impacts) on a player, NPC or creature
Abilities.PlaySequence(vukah, new Guid("a837f190-d163-4ef5-a48e-3ea7caac7296"));   // the Vukah's melee swing
Abilities.PlaySequence(player, new Guid("13fd798d-033a-494b-95e8-76fe817202b5"), SequenceOptions.Queue);  // the Greet emote
Abilities.PlaySequence(player, new Guid("deff43ba-530a-4bee-be84-9b3c781e9556"));  // a staff cast: input states held

// 5. A Kiln native for Impact programs (ECALL "mymod.Chill" from a program; see the contract below)
Abilities.Natives.Register("Chill", argc: 2, call =>
{
    var target = call.GetEntity(1); var seconds = call.GetFloat(0);
    Combat.Damage(target, (int)(seconds * 3), call.Impact.Root);
    return 1;                                    // the value the ECALL pushes (the program gets it one step later)
});

// 6. Observe (one step late) and wrap (synchronous, job thread) the game's natives
[Subscribe] void OnHit(ImpactDamageEvent e) => Log.Info($"{e.Attacker} -> {e.Target} AttackMod {e.AttackMod} {e.Damage}");
Abilities.OnDamage((ref DamageCall c) => { if (c.Attacker.IsPlayer && c.Target == boss) c.AttackMod *= 0.5f; });

// 7. Buffs through the game's applyBuff (a BuffType GUID), resources and programs
await Abilities.ApplyBuff(target, new Guid("be0e7626-e95f-4a14-844a-2af52501698e"), TimeSpan.FromSeconds(6), caster);
Abilities.GrantImmunity(player, GameBuffs.Ids.Hemotoxin_5ac4f364);          // never gets Hemotoxin (dev.32.37, "Buffs" below)
await Abilities.RemoveBuffs(player, BuffSlots.Debuff);                      // cleanse every debuff
[Subscribe] void OnBuff(BuffGainedEvent e) => Log.Info($"{e.Target} got {e.Buff.DisplayName}");
int? mana = Abilities.Attributes.Get(player, AbilityResource.Mana);        // Health, Mana, Stamina, SpecialAbility
Abilities.Attributes.Add(player, AbilityResource.Stamina, -10);
uint id = Abilities.Programs.Register(File.ReadAllBytes("my.kimp.bin"));   // usually: kiln.assets resources (below)
```

Focus (`AbilityResource.SpecialAbility`) filling up: the game's own notification (the weapon glow and its sound) can be
observed and fired with `Abilities.SpecialAbility` (since 0.2.0-dev.32.37): [special-ability.md](special-ability.md).
The focus bar's place on screen and its tick marks: [player-bars.md](player-bars.md).

## Resolved critical-hit attributes

Since 0.2.0-dev.32.2, `Abilities.Crit(entity)` reads a `CritStats` snapshot of the caster's resolved attributes, including
active gear, talents and buffs. It returns null if any of the seven reads fails. The read is **tick thread only**;
`ChanceFor` and `FactorFor` are pure calculations on the snapshot.

| Value | Meaning |
|---|---|
| `Chance` | Generic critical chance, already clamped by the game to its maximum before the adders |
| `MeleeAdder`, `RangedAdder`, `MagicAdder` | Additional chance for each selected attack category; categories are independent |
| `VsSoakedAdder` | Additional chance against a soaked target |
| `DamageMod` | Generic raw critical factor |
| `DamageModVsSoaked` | Additional raw critical factor against a soaked target |

`ChanceFor(melee, ranged, magic, soaked)` returns `Chance + (soaked ? VsSoakedAdder : 0) + (melee ? MeleeAdder : 0) +
(ranged ? RangedAdder : 0) + (magic ? MagicAdder : 0)`, **without clamping**. The float additions run in that order, the
game's (since 0.2.0-dev.32.25; before, the soaked adder came last, which could differ from the game by one rounding step). For an eligible hit the roll succeeds when
`chance >= roll`: 1 or more always passes, negative never passes, and zero passes only on a zero roll. This does not
override a hit's own critical-hit eligibility, and a successful roll need not produce a damaging critical hit.

`FactorFor(soaked)` returns `DamageMod + (soaked ? DamageModVsSoaked : 0)`. This is the game's **raw critical factor**:
a critical hit adds `(factor - 1) * reference damage`. It is **not a multiplier of the final hit**, which can include
other additive bonuses.

For other float-valued attributes, `Abilities.Attributes.GetFloat(entity, component, attribute)` reads the same slot as
`Abilities.Attributes.Get`, reinterpreting its four bytes as a float rather than returning the integer bit pattern.
It is tick thread only and returns null on a failed read. Use `Get` for attributes the game stores as integers.

## Scripted abilities
`Abilities.Register(AbilityDefinition)` returns an `AbilityHandle` (Dispose to remove; also on mod unload).

| Field | Meaning |
|---|---|
| `Id` | `"<modid>:<name>"`, the same on both sides |
| `DefaultKey` | client key ("G", "Shift+F"); the player remaps it in the Kiln menu's Keys tab. Null = no key |
| `ChatCommand` | a chat command that casts it (`/nova`); `/cast <id>` always works. Vanilla players can use both |
| `Cost` | `AbilityCost(Mana, Stamina, Special)` attribute points, checked then paid when the cast starts |
| `Cooldown` | Kiln's own, per caster (the game has no player cooldown system) |
| `CastTime` | cast lock: no other Kiln ability for this long (the game's own attacks are not locked) |
| `CastSequence` | optional action sequence the caster plays at cast start (`PlaySequence`) |
| `Targeting`, `Range` | `Self`, `Forward` (a point `Range` m ahead of the caster's body yaw), `NearestEnemy` (refused without one) |
| `PlayersOnly` | keys and commands only for players (default); `Abilities.Cast` from server code works for any actor |
| `CanCast` | extra check: return a refusal reason or null |
| `OnCast` | `Func<AbilityCast, Task>` on the server's tick thread; `cast.At(t)` waits until t after the start |

Cast flow (server): unknown ability → cast lock ("busy casting") → cooldown ("cooldown 3.2 s") → targeting →
`CanCast` → `AbilityCastEvent` (cancelable; `Cost` writable; `Reason`) → cost check ("not enough mana (12/40)") → pay
→ cooldown + lock start → `CastSequence` → `AbilityCastedEvent` → `OnCast` (exceptions go to the mod's log).

Since 0.2.0-dev.33.38 the server keeps cooldowns and cast locks for the player's account across reconnects, using the
Steam ID when the game account is unknown. Without either ID they last only for that login. Another player taking the
slot starts with their own timers.

The cast lock does not stop the caster from moving. A `CastSequence` holds the character still only if the game's
sequence itself does. In a game client, `GameInput.OnSample` can release `Dodge` and `Jump` for the cast, and
`WasPressed(GameAction.Jump)` can cancel it ([client-game-input.md](client-game-input.md)). Kiln has no way yet to stop
the movement stick, sprint or glide during a cast.

Triggers:
- **Key** (Kiln client with the mod): `KeyBindings` → channel `kiln:abilities` (`CastRequest`, not required for mod
  sync) → the server validates with the sender's player entity → `CastReply` (refusal toast, a HUD cooldown line
  bottom right).
- **Chat**: `/cast <id>` and the ability's `ChatCommand` (Kiln.Chat), players only.
- **Server**: `Abilities.Cast(caster, id)` from any handler (a kill, an interact, a timer, an NPC's turn).

`AbilityCast`: `Caster`, `Target`, `Position`, `CasterPosition`, `CasterYaw`, `Origin`, `At(TimeSpan)`,
`Impact(template, at, configs)` (`RunImpact` with `Root = Caster`), `Damage(target, amount)` (kiln.combat),
`PlaySequence(guid)`. `Abilities.CooldownLeft/ResetCooldown`.

## Per-cast tweaks of the game's own abilities
**`ImpactStartingEvent`** (cancelable): an instance exists with the game's config values and has **not run yet**.
Change its variables (`Set(key, value)`, `SetFloat`, `Scale`, `Instance.Write`) or `Cancel()` (its entity is
destroyed before the first run). Keys: a variable alias or debug name of the program (`"NoiseRange"`, `"Damage1"`,
`"SpawnTemplate_Pre"`), a config id (`"0xa19409b2"`) or an alias of `ImpactConfigIds` (`AttackMod`, `Damage`,
`BuffType`, `Duration`, ...). Values: float, int, bool, `TimeSpan`, `Guid` (template/buff references), `DamageSetup`,
`byte[]`; converted to the variable's type.
- **Holds.** Handlers run on the tick thread, so while anyone subscribes Kiln holds each new instance for one step:
  its first `runImpact` is skipped until the handlers ran in the next Pre (one step: 17 ms at best, longer on a slow or
  empty server).
  `Abilities.HoldPrograms(ids)` narrows that to some programs (the union over all mods; no filter = every new
  instance is held). Since 1.0 `Abilities.HeldPrograms` reads that union back (any thread, each id once; empty = no
  filter, so every new instance is held while anyone subscribes; a filter leaves it when its handle is disposed or its
  mod unloads, and a call of a mod that already unloaded adds none).
  Lab: `held: the instance had not run when the handler saw it (flags 0x1)`, then `after release it
  ran with the handler's value: NoiseRange 33, flags 0x3`. Whether a held projectile or explosion still gets its
  first-step collision events is on the client checklist.
- **Observe only**: `ImpactStartedEvent` (the same moment, no hold), `ImpactEndedEvent`.
- **Natives**: `ImpactNativeEvent` and its typed forms (observe; posted in the next Pre with a copy of the arguments
  taken right after the call): `ImpactDamageEvent` (applyDamage: `Attacker` args[1], `Target` args[2], `Position`,
  `AttackMod` args[6], `Damage` args[14], `Blocked` args[0], `Result`), `ImpactBuffEvent` (`Buff`, `Target`,
  `Duration`), `ImpactSpawnEvent` (`Template`, `Position`, `Spawned`). `Abilities.Natives.Observe("getTransform")`
  adds any other vanilla native. Their `Impact.Root` is read at the call (since 0.2.0-dev.33.25), so a program that ends
  its entity in the step it calls the native (an area's explosion dealing damage) still names its caster; where the ECS
  bridge is off it is read in the next Pre, as before.
- **Rewrite or cancel a native call (job thread)**: `Abilities.Natives.Wrap(name, (ref NativeCall c) => …)` runs
  synchronously inside the sim step on the thread that runs the program: read and change argument variables
  (`GetFloat/SetFloat(i)`, `Bytes(i)`), `CallOriginal()`, `Return(v)` / `Cancel()`; the game's native runs after the
  last handler unless one decided. `Abilities.OnDamage((ref DamageCall c) => …)` is the typed applyDamage form
  (`AttackMod` changes this call only: Kiln restores the variable after the hit). Rules: touch only the call; no
  tick-thread API; thread-safe handlers; a throwing handler is logged (3 times) and skipped. On the dedicated server
  the lab saw these calls on the tick thread; a client host may run them on job threads.

Since 0.2.0-dev.32.16, `NativeCall` resolves the `keen::ImpactVariable` stride and named fields once through `kiln.types`. A missing `size` or `offsetInBytes` refuses that argument's byte view (empty, so typed setters write nothing); a missing type field makes `VariableType` return 0. The two readers have separate checks, so losing a data offset does not disable the type read. A warning in `kiln.log` names a missing or invalid layout. The handler must belong to a mod to call `Bytes`.

## Hit cause attribution and owner resolution

Combat events arrive after transient impact or buff entities may already have despawned, wrapper templates often read
`Generic_Empty` or `Base_Impact_Equipment`, and related spawns (such as Fire and Ice totems) can share one Impact
`ProgramId`. `Kiln.Abilities` provides bounded, lazy snapshot attribution (zero overhead until a mod queries
`Abilities.CauseOf`, `Abilities.OwnerPlayerOf`, or calls `Abilities.EnableOwnerResolution()`):

- **`Abilities.OwnerPlayerOf(entity)`** (`[ServerOnly]`, `[AnyThread]`): resolves the transitive root player `EntityId`
  across `Spawn.OwnerPlayerOf` chains, snapshotted impact parents, buff casters, and player equipment/perk/gem links.
- **`Abilities.CauseOf(...)`** (`[ServerOnly]`, `[AnyThread]`): overloads for `EntityDamagedEvent`, `EntityHurtEvent`,
  `in DamageCalculation`, and `(EntityId attacker, EntityId source, uint impactId, uint programId = 0)`. Returns a
  `HitCause` (`OwnerPlayer`, `Kind`, `Item`, `SkillId`, `ProgramId`, `TemplateName`, never-null `DisplayName`, and
  `OriginEntity`).
- **`HitCauseKind`**: `Unknown` (0), `Direct` (1, weapon/spell/ammo/consumable), `Summon` (2, totem/skull/wisp),
  `DoT` (3, `applyBuff` status effects), `Proc` (4, armor/weapon perk procs), `Skill` (5, `SkillIdComponent` skill
  node impacts), `Gem` (6, weapon socketed gems), and `Mod` (7, entities created through `Kiln.Spawn`).
- **Generic wrapper skipping and shared programs:** when an impact shot has `Generic_Empty` or `Base_Impact_Equipment`,
  `CauseOf` walks snapshotted parents (such as a thrown totem entity and thrown consumable `ItemId`) so Fire Totem and
  Ice Totem hits remain distinct even when both share the same Impact `ProgramId`.
- **Direct hits and periodic damage.** A light melee hit or Fireball impact stays `Direct` even when
  its program applies a status. The later poison or burning hit from the buff's own entity or impact
  is `DoT` (including late buff slots, live buff components on the tick thread, and `DamageCalculation`
  callbacks). A refused status application leaves the source unchanged, a `ResetTime` refresh keeps the
  running buff's established caster and item, and reused entity/impact ids or world transitions do not
  carry an old buff snapshot onto a new hit. Kiln keeps a more specific `Gem` or `Mod` origin when it
  can identify one.
- **`Abilities.EnableOwnerResolution()`**: activates snapshot tracking eagerly (and connects `Kiln.Combat`'s owner
  resolver when available on the loaded host).

**Server-only vs joined-client availability.** Attribution APIs are `[ServerOnly]`: on a dedicated server or a hosting
game client, all server-side impacts, buffs, equipment procs, and spawn chains resolve. On a joined client there is no
local server simulation, so `Abilities.OwnerPlayerOf` returns `EntityId.None` and `Abilities.CauseOf` returns
`HitCauseKind.Unknown` (passing null for an event argument still throws `ArgumentNullException`).

## Running impacts, programs and sequences
- `RunImpact(template, position, ImpactOptions)`: spawns the template (DoNotSave, untracked unless `Track`) with
  `ImpactHierarchy {parent, root, -, permission} = Root` and the root's `Faction` (or `Faction`) as spawn components,
  then sets `Configs` as overrides that Kiln writes into the new instance after the game copied its own configs and
  before its first run. Lab: `the game copied the template's config: NoiseRange 25 (template 25, program default
  20)`, `overrides applied before the first run: NoiseRange 40, AttackMod 2.5, PostWaitTime 00:00:00.3000000`,
  `ImpactHierarchy root from the spawn component: 2542`.
- `RunProgram(programGuid, position, options)`: the game's generic impact template (`DefaultImpact`,
  `e97a20a4-4ea2-4767-89ae-c41ff45848c1`) with an `Impact` spawn component for that program. **Pass `Root`** for
  anything a player casts: without it the entity has no ImpactHierarchy and `getRoot` gives 0 (impact-asm saw
  `isEnemy(0, x)` still work with `Faction = 7` [hyp: it falls back to self]).
- `PlaySequence(actor, sequenceGuid, abortCurrent = true)` / `PlaySequence(actor, sequenceGuid, SequenceOptions)` on
  players, NPCs and creatures: the game's own helper (`abilities/TriggerSequence`, 0x369d0) that emotes, death, fall
  damage and 80 other call sites use: it fills `ActorInput.triggerContext` {sequenceRuntimeId {sequence, time, actor,
  callIndex}, trigger 24 ExternalAbortAndOverride (`AbortCurrent`, default) or 22 ExternalTrigger
  (`SequenceOptions.Queue`, the emotes' trigger)}, input type 0x38 as emotes; the actor's sequence system starts it in
  its next step and `NetworkActor` replicates it. Only sequence GUIDs the game has are accepted. Lab, no player: `the
  Vukah's Actor.sequenceRuntimeId is the swing now (0x485a4a65)` and `the swing's SpawnImpact events ran server-side: 2
  instance(s) of program 0c3a7176 (root 2542)`. A sequence also runs its own PayUsageCost and SpawnEntity events (a
  player's Fireball cast pays mana and fires the equipped ammo).
  - **Players**: the earlier "works on NPCs only" was the test sequence: a staff cast is input-gated
    (KeepAlive/Loop events wait for InRangeCombat / InRangeCombatShooting, which a player's held input sets) and ended
    at its first gate, 0.2 s in, before its animation. Emotes, melee attacks, consumables and wand attacks have no
    gates. `SequenceOptions.HoldInputs` (default true) holds those states in the running sequence's own state mask
    (replicated) until each gate has passed, each loop body plays once, then gives them back. Evidence:
    docs/re/abilities.md §9. Lab, a player-template entity (`1_Player`): `the Greet emote plays on the player
    character for 92 steps (3.83 s) ... (NetworkActor.triggerType 22)`, `a melee attack ... plays on the player for 41
    steps`, `Fireball cast: 5 steps without the hold, 46 with it (replicated states seen 0x40000e000000)`. (A bow shot
    played the same way, `4 steps without the hold, 18 with it`, until Kiln began to refuse sequences that consume the
    used item: `PlaySequence` gives the game none, and the lab now checks the refusal.) For food, drinks and potions use
    `UseItem` ([Using an item](#using-an-item-since-020-dev303-mod-api-0213)): it gives the game the used item.
  - **Did it start?** Since 1.0, if no sub-sequence accepts the actor's state, `TryPlaySequence` returns
    `RequirementsNotMet` and `PlaySequence` returns `false`. A successful call means the game received the trigger.
    Check `Abilities.LastSequencePlay(actor)` after the next step for `Pending`, `Started` or `Dropped` and a reason.
    `SequenceDroppedEvent` also gives the original actor, sequence and trigger time when the actor leaves or the
    trigger clears, changes or waits six steps without a visible start. The server keeps the latest 256 drops
    between drains. A timeout neither cancels a trigger nor refunds a payment made when the call succeeded.
    A replacement can arrive in the same step. Match the sequence as well as the actor.
    Tracking needs the server's 1.0 abilities service and the game's actor layout. Older services and plain calls
    inside a native handler use the original trigger path. They leave no new record. Call from Pre or Post for tracking.
  - C: `sequence_play(entity, id, trigger | 0x10000)` holds (the flag is a Kiln extension; older services answer
    `INVALID_ARGUMENT` and the managed API retries without it).
  - **In a vanilla client joined to a lab, the player's own character:** the Greet and Dance emotes (`queue`, trigger 22) animate on the player's own screen
   ; the greatsword whirl (trigger 24) swings the held tool with the game's hit markers on the
    chests it struck; the held staff cast runs 1.9 s on the server with
    `states 0x400008000000` (InRangeCombatShooting) replicated and the client shows the cast pose and the sequence's own
    ammunition HUD. A cast started this way spends nothing and fires nothing: `PayUsageCost` and the ammo's
    `SpawnEntityEvent` read the trigger context's used item / ammunition, which `PlaySequence` leaves empty (mana 255
    before and after). Filling `ActionSequenceTriggerContext.usedItem/usedAmmunition` (+0x30/+0x44 ItemInstanceInfo)
    from the actor's equipment is the next step for "cast the equipped spell"; FireNova-style abilities spawn their own
    impacts and are not affected.
- `ApplyBuff(target, buffGuid, duration?, source)`: a buff or debuff through the game's own applyBuff native, run by a
  small program Kiln builds and registers at first use (`6b696c6e-6275-4666-8000-000000000001`: applyBuff(Buff,
  Target, -, -, Duration), DSELF). A buff is named by its BuffType GUID; its id is FNV-1a of the GUID (the potion's
  heal-over-time `be0e7626-e95f-4a14-844a-2af52501698e` = `0x339519bd`). Buff GUIDs appear wherever data references a
  buff (`ApplyBuffEvent.buffTypeOverride`, BuffType configs); the collection itself lists only ids. Lab: `ApplyBuff ran
  the game's applyBuff ... result 1` and `the buff's own program (e34f34e4, 0x97faba7b) started on buff entity 2558
  (root 2543)`; that buff did not heal a Vukah (it probably heals players only: client checklist).
- `RemoveBuff(target, buffGuid)` and `RemoveBuff(target, buffId)` (dev.27): `Task<BuffRemoveResult>` through the game's
  own removeBuff native, run by a second Kiln program (`6b696c6e-6275-4666-8000-000000000002`:
  removeBuff(WasRemoved, Buff, Target), Done = 1, then up to 30 steps of waiting, DSELF). Kiln reads `Done` and
  `WasRemoved` from the live program instance at each step and destroys the helper entity once it has them, so the
  answer does not ride the native event queue (which drops events when it is full); a helper nobody read ends
  itself. The answer arrives about two steps after the call. `Ok` is the game's own `wasRemoved`: false, with a
  reason, when the entity did not have the buff, when the game refused the helper entity, when the helper went away
  before it was read, when the server world closed meanwhile (the task still completes: a hosted session that ends
  leaves nothing waiting), or, after 5 s, when the program never answered. On success
  `BuffRemovedEvent(Target, Buff, Mod)` is posted first. The id overload passes 16 bytes with
  that id's FNV-1a (the game hashes buff references and reads nothing else), so a `GameBuffs.Ids` constant or a listed
  `EntityBuff.Id` works. The game answers at once, but clears the BuffContainer slot and destroys the buff entity one
  step after the answer: read `BuffsOf` a step later to see it gone. ApplyBuff of a buff the entity already has keeps
  one entry and one buff entity (it renews it; a 6 s buff renewed by a 60 s ApplyBuff showed 5.7 s left, so the
  renewal does not take the new duration), so there is never a second stack to remove: one removeBuff takes the buff
  off. Server, tick thread; a none or absent target throws `ArgumentException`, capability `abilities.buffs` off throws
  `KilnUnavailableException`. Lab (abilities-test): `RemoveBuff: the game's removeBuff says removed ... (2 steps)`,
  `at the answer the slot still held 1; slot and buff entity gone 1 step(s) later`, `RemoveBuff of a buff the entity
  does not have: the game answers not removed`, `on a 1_Player entity: listed 1, removed buff 0x339519bd ...`.
- `ApplyBuffById(target, buffId, duration?, source)` (since 0.2.0-dev.31.33, mod API 0.2.30; Living Legends): a buff
  named by the game's buff id (`GameBuffs.Ids.X`, `EntityBuff.Id`; Rested is `0xcdbe9c80`), for the many game buffs whose
  GUID no data references. The game's applyBuff hashes the reference and reads nothing else (docs/re/abilities.md, "Buff
  references are hashes"), so Kiln passes 16 bytes with that id's FNV-1a, the same bytes `RemoveBuff(target, buffId)`
  passes (one per id, made once). Otherwise as `ApplyBuff`: the same program, the same task (the impact entity), a bad
  argument (id 0, no target) faults the task. An id the game has no BuffType for is not refused: the game's applyBuff
  looks the id up (getBuffType), finds nothing, logs `[apply buff] Unknown Buff '...'` and applies nothing, and the task
  still completes with the impact entity (static, server 26430253: the ApplyBuff native `+0x17ce7e` calls `0x933700`,
  and a null type takes the log path `0x575890` and returns before `applyBuffCore`); check `BuffsOf` when it matters. A name of its own rather than an `ApplyBuff` overload: a method group of
  mod API 0.2.0-dev.26 takes no new overload (Kiln.Contract.Tests' OldCallShapesTests). Server, tick thread: a dedicated
  server, and a game that hosts its world (solo too); a joined player's game shows the buff's icon as the game sends it.
  ```csharp
  await Abilities.ApplyBuffById(player, GameBuffs.Ids.Rested_cdbe9c80, TimeSpan.FromMinutes(10));
  ```
- `RenewBuff(target, buffId, duration, source)` (since 0.2.0-dev.31.34, mod API 0.2.31; Living Legends #31): sets a
  buff's time left to `duration` from now with no gap (a `RemoveBuff` and a new `ApplyBuffById` left the player without
  it for about 2 s). Why a plain second `ApplyBuff` does not do it, from the game's applyBuffCore (static, server
  26430253: `0x15e130`, called from the ApplyBuff native at `0x17cf19`): a new buff entity gets `LifeTime {lifeTime =
  the duration asked for, endOfLife = 0}` (lifetime_init sets the end; `0x15f3e0`) and a zeroed `BuffNetworkData`
  (`0x15f477`). The slot lookup (`0x161540`) takes the slot of the buff type's slot kind that holds this buff id, else a
  free one; it holds nothing back. For a buff the entity already has (`0x15e45b`) it reads the buff type's `applyType`
  (+5): `Invalid` refuses (the buff keeps its end; no game buff of that kind was looked for; Kiln's own buffs are
  `ResetTime` or `Replace`), `ResetTime` (1) sets the end of the one buff entity's `LifeTime` to now + **its own**
  lifetime (`0x15e6af`: `[+8] = now + [+0]`, then the `AppliedBuffEvent`), so the new duration is ignored (the "6 s buff
  renewed by a 60 s ApplyBuff showed 5.7 s" above), and `ReplaceAtEnd` (2) and `Replace` (3), or another buff type in
  the slot, destroy the old buff entity and make a new one of the new duration in the same call (`0x15e49d`). So
  `RenewBuff` finds the buff entity in the target's BuffContainer (kiln.players), stores the new lifetime at `+0` of its
  `LifeTime` (`{lifeTime +0, endOfLife +8}`), and then runs the game's own applyBuff with that duration: the game's
  renewal sets the end. What a joined player sees comes from `BuffNetworkData {lifeTime, endOfLife, buffTypeId, level}`,
  whose one writer on both exes is the game's `buff_network` program, every step, from `BuffComponent`, `Level` and
  `LifeTime` (sigdb/programs; `impact_simulation` and `actor_apply_buff` may write `LifeTime`, never it), so the new time
  reaches the client the way the game's own renewals do. A food buff gets `duration` as it is: the game scales a new
  food buff's time by the player's food skills (`0x15e395`), not a renewal. A buff the entity does not have is applied, as `ApplyBuffById`. Same task as
  `ApplyBuffById` (the impact entity); read `BuffsOf` a step or two later for the new `Remaining`. Faults the task for
  buff id 0, no target, a duration of zero or less, or a duration over seven days. Renews on the server tick thread and requires
  both `abilities.buffs` and `abilities.buff_list`. If Kiln cannot read the slots or update an existing buff's lifetime,
  the task faults. If staging the impact fails, Kiln restores the previous lifetime.
  ```csharp
  await Abilities.RenewBuff(player, aura, TimeSpan.FromMinutes(10), player);   // the aura stays on, 10 min from now
  ```
- `GrantBuff(target, buffId, duration, source)` -> `BuffGrant` (since 0.2.0-dev.31.35, mod API 0.2.32; Living Legends
  #31): a buff as a share of the calling mod's own. `grant.Remove()` ends this share only; `grant.Renew(duration)` moves
  only its end (no gap, as `RenewBuff`); `grant.Active`, `grant.Remaining`, `grant.Owner`; `Abilities.GrantsOf(target)`
  lists every mod's live grants on an entity.
  - **What the game allows.** An entity has at most one buff entity per buff id (its BuffContainer slot, the lookup
    above), with one end; applying an id it has renews or replaces that one entity, and `removeBuff` takes it off
    whoever gave it. The game keeps no record of the source. So Kiln cannot keep two buffs of one id apart; it counts
    shares instead.
  - **The shares.** Every grant (any mod's) is a share with its own end. A buff that was on before the first live grant,
    or whose end moved past every end Kiln gave it (the game, or a plain `ApplyBuffById`/`RenewBuff` of any mod), is a
    foreign share with the end Kiln read (`Remaining` null: permanent). The game's buff gets the latest end of the shares,
    so a grant never cuts another share short; ending a grant shortens the buff to the latest share left, and takes it off
    (the game's `removeBuff`) only when no share is left. `Remove()` is Ok when nothing of this grant is left on the
    target, also for a grant that had ended already.
  - **When a grant ends**: `Remove()`, its time running out, its mod's unload, its target leaving the world (a player
    who disconnects, a creature that despawns; Kiln looks once a second), the world stopping or a new session, and the
    buff being taken off by someone else (a plain `RemoveBuff` of the id, the game's cleanse): then every grant on it
    ends, since there is one buff. Grants are never saved. Times are game time (the 60 Hz tick clock), so a paused solo
    world pauses them as it pauses the buff.
  - **`grant.Ended`** (since 0.2.0-dev.32.3; Living Legends, PR #47 review): a `Task<BuffGrantEnd>` that completes once,
    when the grant ends, with why: `Expired` (its own time ran out), `Removed` (its own `Remove()`), `TakenOff` (someone
    else took the buff off or put another in its place: a plain `RemoveBuff`, the game's cleanse or a death, another buff
    in its slot; Kiln sees the buff missing and cannot tell these apart), `OwnerUnloaded` (its mod unloaded),
    `TargetGone` (a player who disconnected, a creature that despawned) and `WorldEnded` (the world stopped, or a new one
    started). A mod awaits it instead of reading `Active` each tick. It completes where Kiln sees the end: at once for
    `Remove()` and an unload, at Kiln's next look (about once a second) for an expiry, a target gone and a buff taken
    off, at the stop (or the next world's first look) for the world's end. The reason is the first end Kiln saw; the task
    never faults. Its continuations never run inside Kiln's step: an `await` resumes on the caller's synchronization
    context (a mod's scheduler on the tick thread), and without one, or with `ConfigureAwait(false)`, on a thread-pool
    thread, which is not the tick thread.
  - **Limits.** A plain `RemoveBuff` still takes the one buff off for everyone. A foreign application while Kiln's end is
    the later one is not seen (the game keeps the later end, so nothing is lost while the grant lasts; when it ends the
    buff ends with it). A buff type that saves with a character (a game buff with `isSaved` set, or since
    0.2.0-dev.33.39 a buff clone explicitly marked `isSaved: true`: `Abilities.IsBuffSaved`) can
    come back with the player at the next join with the time it had left; Kiln does not take that one off (a new grant
    counts it as a foreign share), unless the grant ends at the next join (`GrantOptions.EndAtRejoin`, below). Without
    the option, keep such a grant short and renew it (30 s, renewed every 10 s), so what comes back runs out soon.
    "Taken off by someone else" is the buff missing at Kiln's once-a-second look: a removal and a new application between
    two looks is not seen. A renewal is written whenever it moves the buff's end later by more than a quarter second.
  - **An id the game does not know is refused** (since 0.2.0-dev.32.3; Living Legends, PR #47 review). Before anything is
    written, the grant checks the id against the game's buff table (kiln.gamedata's buffs: the game's buff types and the
    buff clones registered in this world). An id it lacks faults the task with an `ArgumentException` (`ParamName`
    `buffId`) that names the id. Before, the grant was made, the game logged `[apply buff] Unknown Buff`, applied nothing,
    and Kiln's look ended the grant about 3 s later, so a typo in a mod's data was granted again and again. While
    kiln.gamedata cannot say (not loaded, or its world data not ready yet), nothing is refused and the grant is made as
    before. A clone a mod defined is known once it is registered in the running world (`Content.Buffs.Get(id)` finds it).
  - **Ending at the next join** (since 0.2.0-dev.32.3; Living Legends, PR #47 review):
    `GrantBuffWith(target, buffId, duration, new GrantOptions { Source = ..., EndAtRejoin = true })` is `GrantBuff` with
    options (a name of its own: a method group that shipped takes no overload); `Source` is GrantBuff's `source`, and
    the defaults are GrantBuff's. Why: the server sends a player's character back to the player's own game every 30 s
    and at the leave, saved buffs and their time left included, and keeps no character between sessions
    (docs/re/characters.md section 4), so a saved type comes back at the next join, wherever the grant stood. With
    `EndAtRejoin`, when the player leaves (or the world stops) while the grant still holds, Kiln notes the character, the
    buff and what the other shares still had (another mod's grant without the option, the game's own buff: the "keep");
    the notes are kept in `kiln/data/abilities/buff-rejoins.json` (at most 4096), so a restart keeps them. At that
    character's next join here, Kiln's look (about once a second) takes the buff off, or shortens it to the keep; a grant
    made at the join before that look counts the leftover as no share, so the buff gets the shares' end. If the rejoin
    removal is already running, a new grant faults with `InvalidOperationException` until it finishes (retry then, as
    for a pending `BuffGrant.Remove`), so the old removal cannot take the new grant off. A refused cleanup keeps its
    note for another try. A note whose
    buff has not come back 30 s after the character is in the world goes (it ran out on another server, or was never
    saved). A buff type the game does not save is never noted. Kiln cannot reach a join to another server or a world
    without Kiln: there the buff runs out as the game counts it. Only for a player's character: another target faults
    the task with an `ArgumentException` (`ParamName` `target`), and a player whose character kiln.characters cannot read
    with a `KilnUnavailableException` (`kiln.characters`). Null options fault it with an `ArgumentNullException`.
  - **`IsBuffSaved(buffId)`** (since 0.2.0-dev.32.3) reports eligibility before the
    [group limit](gamedata.md#player-buff-slots-since-020-dev3338). Game effects follow the live `buffs.saved`
    flag. Through 33.38 the method also reported a clone's raw flag even though the game skipped clones.
    Since 33.39 it returns `true` for a clone only when the capture table includes it. This requires
    `gamedata.buff_clone_save` and an explicit `isSaved` of `true` in the definition or a later edit. Inheritance
    alone returns `false`. An eligible clone should return with its remaining time if there is room. This has
    not yet been seen in a real game. `ArgumentException` for id 0 and for an id the
    table does not have, `KilnUnavailableException` (`kiln.gamedata`) while the table cannot be read. Tick thread; a
    server and a game client alike.
  ```csharp
  var aura = await Abilities.GrantBuff(player.Entity, AuraId, TimeSpan.FromMinutes(10), player.Entity);
  await aura.Renew(TimeSpan.FromMinutes(10));   // no gap
  await aura.Remove();                          // ours ends; another mod's or the game's own share stays
  var why = await aura.Ended;                   // BuffGrantEnd.Removed: no look at aura.Active each tick
  // a saved type for hours: what comes back at the next join is taken off again
  if (Abilities.IsBuffSaved(RoleId))
      await Abilities.GrantBuffWith(player.Entity, RoleId, TimeSpan.FromHours(6), new GrantOptions { Source = player.Entity, EndAtRejoin = true });
  ```
- `BuffsOf(entity)` (dev.27): every buff on a player, creature or NPC (`EntityBuff(Id, Slot, Remaining, Level)`), read
  from the entity's BuffContainer by kiln.players (the same read as `PlayerStates.BuffsOf`, which stays). Server only:
  a joined client has no BuffContainer and gets an empty list. Capability `abilities.buff_list`.
- **Buff ids, events, cleanse and immunity** (since 0.2.0-dev.32.37): see [Buffs: ids, events, cleanse and
  immunity](#buffs-ids-events-cleanse-and-immunity-since-020-dev3237) below.
- `SequenceOf(actor)` (current sequence id/time/call), `SequenceStartedEvent` / `SequenceEndedEvent` (polled every
  step over the actors kiln.world finds, list refreshed every 50 steps; only while subscribed).

### Buffs: ids, events, cleanse and immunity (since 0.2.0-dev.32.37)

The owner's ask of 12-10 ("yea we need that api", with Hemotoxin and Shroud Fatigue as the examples). Code:
`managed/Kiln.Api/BuffId.cs`, `managed/services/Kiln.Abilities/BuffWatch.cs`, `BuffImmunity.cs`, `BuffEvents.cs`; tests
`managed/tests/Kiln.Blocks.Tests/BuffApiTests.cs`.

**One handle for a buff: `BuffId`** (Kiln.Api, beside `ItemId`). The game names a buff by its BuffTypeId, FNV-1a-32 of the
buff's 16 GUID bytes: the id its buff slots, saves and network carry, `GameBuffs.Ids.X`, `EntityBuff.Id`, and the
registry's `game:buff_<8 hex digits>`. `BuffId` converts implicitly from a `uint` id and from a `Guid` (hashed as the game
hashes it), and to a `uint`, so every buff API that takes a `uint` takes a `BuffId` and the new ones take all three:

```csharp
BuffId hemotoxin = GameBuffs.Ids.Hemotoxin_5ac4f364;                 // a generated id
BuffId heal = new Guid("be0e7626-e95f-4a14-844a-2af52501698e");      // a GUID: 0x339519bd
var fatigue = BuffId.Parse("game:buff_51098401");                     // or "0x51098401", "buff_51098401", a GUID text
Log.Info($"{hemotoxin.DisplayName} {hemotoxin}");                     // "Hemotoxin 0x5ac4f364" (never null or empty)
await Abilities.RemoveBuff(player, hemotoxin);                        // the shipped uint overload takes it
await Abilities.ApplyBuffById(player, BuffId.Of(someGuid));           // a GUID where an id is asked for
if (buff.Buff == GameBuffs.Ids.Hemotoxin_5ac4f364) { }                // EntityBuff.Buff / PlayerBuff.Buff; == with a uint
```

`DisplayName`, `DisplayNameSource` and `DisplayNameIn(language)` are the buff's (`EntityBuff.DisplayName`'s; "No buff" for
`BuffId.None`). No shipped method got a `BuffId` overload (a shipped method group takes no new overload,
[contract.md](../modding/contract.md) "Additive in source"): the conversions do the work, and the new methods below take a
`BuffId`. A `Guid` does not reach a `uint` parameter by itself (C# chains no two conversions): `BuffId.Of(guid)` does.
The conversion to `uint` widens further like any `uint` (a `long`, a `double` parameter takes it too), so pass a `BuffId`
only where a buff id is meant; overload resolution with the shipped `(uint)`/`(Guid)` pairs is never ambiguous (a `BuffId`
reaches only the `uint` one). A `switch` on `GameBuffs.Ids.X` cases switches on `buff.Value` (a pattern takes no user
conversion).
`BuffSlots` (flags: `Food`, `Buff`, `Debuff`, `Rested`, `TerrainDebuff`, `All`) names the game's slots;
`EntityBuff.IsIn(slots)` and `PlayerBuff.IsIn(slots)` test one.

**Cleanse by slot: `RemoveBuffs(target, slots)`** -> `Task<IReadOnlyList<BuffRemoveResult>>`: every buff the entity has in
those slots, each through the game's own removeBuff exactly as `RemoveBuff(target, id)` (the HUD, the effect and the
timers stay the game's; a `BuffRemovedEvent` each), one result per buff tried in `BuffsOf` order, empty when there was
none; a buff whose removal cannot start (the ImpactRegistry not loaded yet, the world closing) is a result with `Ok`
false and the reason, and the others still go. Throws `ArgumentException` for no target, a target not in the world, or
`BuffSlots.None`. Capabilities
`abilities.buffs` and `abilities.buff_list`; server, tick thread.

**Buff tags: what kind of buff a buff is (since 0.2.0-dev.32.37).** `BuffTag` names a kind: the premades `Poison`,
`Fire`, `Frost`, `Slow`, `Bleed`, `Shroud`, `Stun`, `Wet`, or a mod's own (`new BuffTag("arcane")`, a lower-case word;
JSON writes the name). `BuffTags.Of(buff)` gives a buff's (Frost Slow is `Frost` and `Slow`, Shroud Fire `Shroud` and
`Fire`), `BuffTags.Has`, `BuffTags.Tagged(tag)`, `BuffTags.Known`, `EntityBuff.Tags` / `EntityBuff.Has(tag)`.
- *Where the tags come from.* A buff record carries no damage type: the item or attack that applies it carries the
  DamageSetup (the Poisoned program's `Damage` config is filled by whoever applies it). So Kiln's table is made from what
  the records do say, by `tools/bufftags/bufftags.py` and the rules in `tools/bufftags/rules.json` (data): the attributes
  a buff's program lowers or writes (`Movement_Mod` lowered on a debuff is `slow`: frost, mud, tar, bile;
  `FogResistance_MaxSubstract` or `DamageSusceptibility_Fog` is `shroud`) and the game's name every record of one family
  shares (16 "Burning", 15 "Poisoned"). 89 of the 274 game buffs have a tag (game data build 1273043). The table is
  embedded in Kiln.Abilities (`BuffTags/buff-tags.json`); a buff it does not list gets the tags of its English game name
  at run time (a mod's clone of Poisoned is poison).
- *Made from the repo alone.* The script's input is committed: `tools/bufftags/data/buffs.json`, each game buff's name,
  slot and attribute changes, with the data build it came from (the table records it under `"data"`). `bufftags.py`
  regenerates the table from it and `bufftags.py --check` (and `tools/bufftags/tests`) fails when the table is stale. For a
  new game build: `bufftags.py extract --bundle <export>` from a data export of the game's buff collection with each
  record's program read (build 1273043's was the open datamine Destrayon/Unshrouded's `planner/data/bundle.json`), then
  `bufftags.py`, and commit both.
- *After a game update.* The table names buffs by id, the hash of the buff's GUID, which a game update keeps. A buff the
  update adds is untagged until the table is made again (unless its English name matches a name rule, read at run time),
  a removed one is never seen, and none is tagged as something it is not.
- *Mods add tags*: `BuffTags.Add(buff, tag)` (until disposed or the mod unloads), a status block's `tags`, and
  `"buffTags": { "0x741a5d15": ["poison"] }` beside the sections of a `blocks/*.json` file (a buff by id, `game:buff_<id>`
  or GUID; until the mod makes its blocks again). Kiln's own tags stay.
- **Cleanse by kind: `RemoveBuffsTagged(target, tag, slots = Debuff | TerrainDebuff)`**: every buff the entity has in
  those slots with that tag, each through the game's removeBuff as `RemoveBuffs` (one `BuffRemoveResult` per buff). The
  blocks' `cleanses` is this. Capabilities `abilities.buffs` and `abilities.buff_list`; server, tick thread.

```csharp
await Abilities.RemoveBuffsTagged(player, BuffTag.Poison);           // an antidote: Poisoned and Hemotoxin
foreach (var b in Abilities.BuffsOf(player)) Log.Info($"{b.DisplayName}: {string.Join(", ", b.Tags)}");
using var mine = BuffTags.Add(GameBuffs.Ids.Punctured_01df5ec0, BuffTag.Bleed);
```

**The next hits dealt by a buff's holder: `OnHitDealtWhile(buff, handler, options)` (since 0.2.0-dev.32.37).** Runs the
handler for each hit dealt by whoever has the buff (a player, a creature, an NPC), from kiln.combat's
`EntityDamagedEvent`: `BuffHitDealt` gives `Holder`, `Buff`, `Target`, the `Hit` itself (its amount and `Attacks`),
`Count` (1 for the first hit of this application) and `Last`. `HitDealtOptions`: `Hits` (the next N hits of each
application; null every hit), `Attacks` (`AttackCategories` filter; none: any kind), `Targets` (`TriggerTargets`:
`All`, `Creatures` or `Objects`, since 1.0, using the game's `Movement` component), `Consume` (the buff is taken off
through the game's removeBuff with the last hit; the game's buffs have no stacks, so it goes whole).
- What counts: a game hit (not `Combat.Damage` or `Combat.DamageOfKind`, not a hit of the building blocks' triggered
  effects, statuses or abilities, which carry `AttackCategories.Other`, so an effect or a handler's own damage never counts) that took health from another
  entity. A Kiln spell's or Kiln weapon's own delivery hits are not marked (since 0.2.0-dev.32.37) and count as the game's do.
  `CountKilnHits = true` counts Kiln's own hits too (then the handler's own damage is a hit dealt: bound it with `Hits` or
  `Consume`); the game's few `Other` hits count only with it as well.
- One hit counts once: a hit on a weak spot with health of its own changes the weak spot and the creature (two
  `EntityDamagedEvent`s, one `ImpactId`) and counts as one hit, its `Target` the creature (`EntityDamagedEvent.RootTarget`;
  `Hit.Target` is the level the event reports). An area hit counts once per creature it hit, and a zone's next tick (a
  later step) is a new hit.
- An application is the buff's entity: applied again after it ended, replaced, or refreshed with more time than it had at
  the last hit, it starts over. Each registration counts on its own. It holds until disposed or its mod unloads. Tick
  thread, server. Status blocks' `onHitDealt` is this.

```csharp
// "Empower" (a StatusBlock's handle: its Guid is the buff): the next 3 melee hits set the target on fire; the status goes
// with the third
Abilities.OnHitDealtWhile(empower.Guid, h => Abilities.ApplyBuffById(h.Target, GameBuffs.Ids.Burning_25e2886a),
    new HitDealtOptions { Hits = 3, Attacks = AttackCategories.Melee, Consume = true });
```

**Healing received while a buff is on: `AddHealingReceivedWhile(buff, share)` (since 0.2.0-dev.32.37).** One more share of
[Combat's healing received](combat.md#healing-received-since-020-dev3237): while an entity has the buff, the heals it
receives change by the share (0.25 a quarter more, -0.5 half): for a buff a mod does not make, such as the game's
Hemotoxin. A status block (and a perk, talent or affix) says it with `Stat.HealingReceived` in its `modifies`, which grants
Kiln's healing-received attribute through the game's own apply.

**Buff gained and ended: `BuffGainedEvent` and `BuffEndedEvent`.** `BuffGainedEvent(Target, Buff, Slot, Remaining,
Level, BuffEntity)` comes when an entity has a buff it did not have at the previous step, whatever put it there (an
enemy, a food, a potion, the game's programs, a mod). `BuffEndedEvent(Target, Buff, Slot, Reason, Mod)` comes when one is
gone: `BuffEndReason.Expired` (gone at its end, within 0.1 s), `Removed` (gone earlier: a cure or cleanse such as the
Hemotoxin Antidote or a cleansing tonic, a death, the game's programs, another buff that took its slot, an immunity, or a
mod's `RemoveBuff`/`RemoveBuffs`, and then `Mod` names that mod), or `TargetGone` (the entity left the world). Both are
posted on the tick thread in Pre, the step after the game changed the slot, only while subscribed; `BuffRemovedEvent`
(Kiln's own removals only) stays as it was.
- *How.* The game has no buff callback Kiln can attach to on every path: the applyBuff native is one caller of the game's
  applyBuffCore among several (a sequence's ApplyBuffEvent, the food and potion uses call it directly), and a buff ends
  when its entity's lifetime runs out. So Kiln compares the buff slots of the entities it watches once a step: one
  kiln.playerstate read per entity (`t_buffs`: the BuffContainer's 38 slots plus up to 112 expanded Buff bank rows on a
  server since 0.2.0-dev.33.38 — up to 150 rows — and each buff's BuffNetworkData), against arrays it keeps per entity.
  A step where nothing changed allocates nothing (a test counts the bytes) and posts nothing; nothing touches the disk.
  Expired and Removed are told apart by the buff's `endOfLife` against the server's program time. The game drops that
  end a step before it empties the slot, so Kiln keeps the last one it read. Up to 33.26 it did not, and a buff that
  ran out was reported as `Removed`.
- *`Remaining` and `Level` of a gain.* The game often fills in a buff's end and level one to three steps after the buff is in its
  slot. The event does not wait for them: `Remaining` is then null and `Level` 0. Read them a few steps later with
  `Abilities.BuffsOf(e.Target)`.
- *Who.* Every player in game (the roster is read again at each join and leave, every second while a player in game has
  no entity yet or the list cannot be read, else every 10 s: listing the players allocates, a quiet step does not; a list
  that cannot be read keeps the players it had) while anyone subscribes;
  other entities only when a mod asks: `Abilities.WatchBuffs(entity)` -> `IDisposable` (ends with the mod, and when the
  entity leaves: the id may come back as another entity), and the targets of immunities. With no subscriber, no immunity
  and no `WatchBuffs`, nothing is read.
- *Limits.* A buff the entity had when Kiln began to watch it (a player's saved buffs at the join; the buffs of the world
  before the first subscriber) is no gain. A renewal, replacement or level change of a buff it keeps (the game's refresh
  and replace, `RenewBuff`; a new buff entity or a new `endOfLife` for the same id), or a buff moving between the game's
  16-row Buff window and Kiln's 112-row bank (since 0.2.0-dev.33.38), is no event; one buff swapped for another in one
  step is an end and a gain; the same id in two slots counts as two. A buff on and off within one step is not seen. A
  death ends what the game clears as `Removed`; the player entity stays (slot + 1), so the respawn gains nothing new. A
  world that stops posts no ends (the next world's first step starts over). Server only: on a dedicated server and in
  the world a game hosts (its server world); a joined client has no buff slots and posts nothing, so no client acts on
  server state.
- *Cost (review 12-11, updated 33.38).* Per watched entity and step: one `t_buffs` call (38 twelve-byte slot copies,
  plus any occupied rows in Kiln's bank on a server, and one component lookup per buff held) and a compare of at most
  150 small records against the previous step's; nothing allocated, no disk. The managed side over a fake game
  (`The_per_step_diff_is_cheap_and_allocates_nothing`, on a rented server): 16 players with 8 buffs 4.3 us a step, 64 players with 24
  buffs 29 us, the same plus 64 watched creatures 32 us, 0 bytes over 2,000 steps. A changed or reordered step uses
  pre-sized O(n) scratch tables (0 bytes allocated for window↔bank reorders at 150 rows) plus any events it posts.

**Immunity: `GrantImmunity(target, buff)`** -> `BuffImmunity` (a one-liner), and `GrantImmunityForAll(buff)` for every
entity:

```csharp
Abilities.GrantImmunity(player.Entity, GameBuffs.Ids.Hemotoxin_5ac4f364);     // this player never gets Hemotoxin
using var all = Abilities.GrantImmunityForAll(GameBuffs.Ids.Shroud_Fatigue_51098401);  // nobody gets Shroud Fatigue
bool safe = Abilities.IsImmune(player.Entity, GameBuffs.Ids.Hemotoxin_5ac4f364);
```

- *The application.* While any immunity holds, Kiln attaches a Before handler to the game's applyBuff native
  (`0x91f30b26`) through kiln.abilities' `native_attach` (every program and site, priority 1100; the path
  [kiln.combat's shelter](combat.md) uses for enemies' buffs). For an immune target it answers "not applied" (error 0,
  value 0, the native's own answer when applyBuffCore applies nothing): no buff entity, no icon, no tick, no effect. It
  covers an enemy's attack, a debuff's own follow-up (the Poisoned debuff's program gives Hemotoxication with applyBuff:
  docs/re/abilities.md, "A buff already running"), spells, traps, and Kiln's own `ApplyBuff`/`ApplyBuffById`/`GrantBuff`.
  The handler runs on the game's program thread: it reads args[0] (the 16-byte BuffTypeReference, hashed) and args[1]
  (the target) and looks them up in a frozen table that a grant or an end replaces; it costs nothing while no immunity
  holds (the attachment is taken off when the last one ends).
- *The rest.* A buff that comes by another path or that the target already had is taken off by the game's own removeBuff
  as soon as the buff watch sees it (one or two steps; `BuffGainedEvent` and `BuffEndedEvent` see it come and go), and
  asked again every 30 steps for as long as the target still has it (since 0.2.0-dev.33.34: up to 33.33 a buff that
  still read the same was not asked again, and stayed until it ran out). **A buff the ground gives at every step (tar) is
  not held off while the target stands in it:** the game gives it again right after each removal, so the player still
  sees it; out of the tar the next of those removals takes it (read in the code, not yet seen in a real game). The other
  paths are applyBuffCore's six other callers (docs/re/abilities.md
  section 13): a food's, drink's, potion's or bandage's ApplyBuffEvent (`actor_apply_buff`), a buff type's own
  `onTimeout.followUp` when it ends, ground materials (`movement_collider`), wet/soaked, temperature, and hunger and
  thirst. So the HUD can show such a buff for a moment and an instant effect of it can land. *Why not earlier (review
  12-11):* none of those paths goes through a native Kiln can attach to; refusing them would need a native hook of
  applyBuffCore itself (S `0x15e130`, C `0x3b3540`: every buff, with sigdb entries and a lab pass on both sides) or of
  actor_apply_buff's call (kiln.rules already answers that function's item removal, `rules/BuffConsumed`, for kept
  consumables; failing the removal there would also stop the food from being eaten, which is policy, not immunity). Not
  done in this lane; noted for a native wave. The ground's path is narrower than that: one call of applyBuffCore in
  movement_collider whose answer nothing reads (server 0x100970, client 0x342ee0 on 27410843 / 27410447), so skipping
  that call would refuse tar without a hook on applyBuffCore itself. It needs a game function of its own; not done. Which path Shroud Fatigue takes (a cast's ApplyBuffEvent or a program's
  applyBuff) is not traced: if it is the cast's, it is taken off a step later rather than refused. `BuffImmunity.BlocksApplication` is false where the attachment is not
  available (`abilities.natives.attach` off): then every buff is taken off this way, and the HUD may show it for a moment.
- *Ends.* `Dispose()`, the granting mod's unload, the target leaving the world (a player: at the step the roster loses
  them, even when the entity lingers, so the next player in that slot does not inherit it; any entity: when its buff slots
  are gone), or the server world stopping (`ServerStoppingEvent`; an immunity of one entity; one for every entity
  outlives a world change): `BuffImmunity.Active`, `EndedBy`. Several immunities to one buff, from one mod or several,
  are fine: the buff stays off while any holds, and when the last ends the attachment comes off at the next step and the
  game's applyBuff is as it was. An ended immunity leaves no handler on its mod. `ImmunitiesInForce()` lists them.
  `GrantImmunityForAll` refuses the buff to every entity at application; a creature that gets it by another path, or
  had it, keeps it unless a mod watches it. (Review 12-11 weighed watching the creatures applyBuff names for such a buff:
  with the attachment on, applyBuff never gives it to them, and the paths that do are not seen by any native call, so
  there is nothing to observe; where the attachment is refused an observer is refused too.)

**What a buff's game data lets a mod change** (the `buffs` registry, [registries/buffs.md](../modding/registries/buffs.md)):
`duration` (the time of an application that gives none), `stacking` (keep, refresh, replace), `magnitude` (its
one amount: a burn's or poison's damage per tick, a slow's share, a regeneration's points), `tick.interval` (a ticking
buff's wait between ticks) and the raw `configs` map; `kind` and `saved` read only. A BuffType record also holds
`factionExcludeMask` and `despawnOnDeath` (docs/re/abilities.md section 10), not registry fields yet. Immunity is the
mechanism above, not a field: the game's own immunity buffs (Hemotoxin Protection `0xd43acc37`, Poison Protection
`0x0dd40c8d`) are buffs whose programs the debuffs' programs check, not a flag Kiln can set on any buff.

**Worked example: Hemotoxin and Shroud Fatigue.** Their `GameBuffs` names (the generated identifiers of a catalog of server
build 26430253, whose `displayName` they come from) and their records (the registry's values on that build):

| Buff | Id | `GameBuffs.Ids` | Slot | Record |
|---|---|---|---|---|
| Hemotoxin ("Health regeneration is halted ... until removed with a hemotoxin antidote") | `0x5ac4f364` | `Hemotoxin_5ac4f364` | Debuff | 356,400 s (99 h), saved, keep; no configs (`magnitude` null) |
| Shroud Fatigue ("By using Shroud magic, your Time in the Shroud is reduced by 4 minutes") | `0x51098401` | `Shroud_Fatigue_51098401` | Debuff | 900 s, saved, keep; `magnitude` -240 (config `0xb80394a0`, sint32) |
| Shroud Fatigue (the second buff of that name) | `0x513d7d7d` | `Shroud_Fatigue_513d7d7d` | Debuff | 900 s, saved, refresh; `magnitude` -240 |
| Poisoned (one of several of that name; its program gives the follow-up Hemotoxication) | `0xc1c49a48` | `Poisoned_c1c49a48` | Debuff | 6 s, replace; `magnitude` null |
| Hemotoxin Protection (the game's own immunity buff) | `0xd43acc37` | `Hemotoxin_Protection_d43acc37` | Buff | 3,600 s, saved |

Hemotoxin does no damage over time: it stops health regeneration while it lasts, and its record carries no amount (its
program's own literals act), so what a mod changes of it is its `duration` and `stacking`, or keeps it off (immunity) or
takes it off (`RemoveBuff`). Shroud Fatigue's penalty is its one amount: `magnitude` -240, the seconds it takes off the
Time in the Shroud (a whole number: a fraction is refused). The damage over time of the Poisoned debuffs is their
program's; a poison whose record carries one amount has it as `magnitude`, this one does not (`magnitude` null).

```csharp
public sealed class Hardy : Mod
{
    public override void OnLoad()
    {
        // 1. Immunity, one line: nobody gets Hemotoxin (or, per player: GrantImmunity(player.Entity, ...))
        Abilities.GrantImmunityForAll(GameBuffs.Ids.Hemotoxin_5ac4f364);

        // 2. Watch them come and go (any source), e.g. to tell the player
        Events.On<BuffGainedEvent>(e => { if (e.Slot == BuffSlots.Debuff) Log.Info($"{e.Target} got {e.Buff.DisplayName}"); });
        Events.On<BuffEndedEvent>(e => Log.Info($"{e.Buff.DisplayName} ended on {e.Target}: {e.Reason}"));
    }

    // 3. A cleanse of your own (a command, an item use): every debuff off, through the game's removal
    public Task<IReadOnlyList<BuffRemoveResult>> Cleanse(Player p) => Abilities.RemoveBuffs(p.Entity, BuffSlots.Debuff);

    // 4. Change the debuffs instead of blocking them: the registry
    public override void OnRegistry(RegistryContext context)
    {
        if (!Kiln.Registry.Registries.Available) return;
        Kiln.Registry.Registries.For(context).Alter(stage =>
        {
            stage.Buffs["game:buff_5ac4f364"].Duration = TimeSpan.FromMinutes(10);   // Hemotoxin: 10 min, not 99 h
            stage.Buffs["game:buff_51098401"].Magnitude = -60;                       // Shroud Fatigue: 1 minute off, not 4
            stage.Buffs["game:buff_513d7d7d"].Magnitude = -60;
            stage.Buffs["game:buff_513d7d7d"].Stacking = BuffStacking.Keep;          // a second cast does not restart it
        });
    }
}
```

Shroud Fatigue's application path is not traced (see *The rest*): `GrantImmunityForAll` either refuses it or takes it off
a step later; the registry change above is the way to soften it without a flash.

The `GameBuffs` names come from the mod's local catalog (`kiln catalog build`, [catalogs.md](../modding/catalogs.md));
without one, use the ids (`0x5ac4f364u`) or `BuffId.Parse("game:buff_5ac4f364")`. Not yet seen in a real game: the
immunity's refusal and take-off on a joined player's HUD, and the events in play (unit-tested over a fake game).
- `Attributes.Get/Max/Add(entity, Health|Mana|Stamina|SpecialAbility)`: the attribute slots through the game's
  attribute code (AttrFind/AttrAdd, formulas re-run; Mana `0x4d7229a8`/`0x6aa2574e`, max `0x17536777`; Stamina
  `0x92410664`/`0x04b6aa8b`, max `0xf443c410`; SpecialAbility `0x9aec7fc4`/`0x046f1fb4`, max `0x9573465b`).

## Explosions (since 0.2.0-dev.32.37)

`Explosions.Explode(at, spec)` makes an explosion at any position: the game's own blast with your damage, owner, push,
reaction, debuff and look, and a crater if you ask for one. Server side, tick thread. Vanilla clients see and hear it
like the game's own, because it is made of the game's own templates and natives; Kiln never writes a voxel or a health
value itself. Evidence: [docs/re/abilities.md](../../re/abilities.md) "Explosions".

```csharp
// a 3 m bomb of the player's, with a crater that obeys their base rights
ExplosionResult r = await Explosions.Explode(pos, new ExplosionSpec
{
    Radius = 3f,
    Owner = player,                                       // kill credit, friends spared, the crater's base rights
    Damage = new DamageSetup { Explosion = 200, Fire = 50 },
    Look = ExplosionLook.Tnt,
    Terrain = new TerrainBlast(3f, TerrainStrength.TntT3),
});
if (!r.Exploded) Log.Warn($"no blast: {r.Refusal}, {r.Reason}");

// exactly 6 m, hits everyone (the owner too), looks like a barrel, no crater
await Explosions.Explode(pos, new ExplosionSpec
{
    Radius = 6f, ExactRadius = true, Targets = ExplosionTargets.Everyone, HitsOwner = true,
    Owner = player, Look = ExplosionLook.Barrel, PushBack = PushBack.Big, Reaction = HitReaction.Heavy,
});
```

**What the game does.** There is no explosion system: an explosion is a short-lived entity whose Impact program
damages what touches its sphere. 98 of the game's 164 `Explosion_*` templates share program `80a2448f`: it waits
`WaitTime`, spawns its `SpawnTemplate` child (a `Terraform_*` crater for TNT, barrels, meteors and mines, placed 1.2 m
up), runs `applyDamage` (plus up to two debuffs) on every non-friend that collides with its sphere in one step, waits
`PostWaitTime`, spawns `SpawnTemplate_Post` and deletes itself. A crater is a separate impact that calls the game's one
terrain native, `terraforming(Remove, radius, damage per hardness)`, once.

**Two ways** (`ExplosionResult.Path`):

| Path | How | Hits within |
|---|---|---|
| `Carrier` (default) | `RunImpact` of the look's vanilla `Explosion_*` template whose size is closest to `Radius`, with Kiln's values written in before its first run | the template's own radius (`ExplosionResult.HitRadius`; `Explosions.CarrierFor(look, radius)` says it beforehand) |
| `Exact` (`ExactRadius`, `HitsOwner`, or `Look = None`) | Kiln's program `explosion_area` (`6b696c6e-6578-706c-8000-000000000001`, `Explosions/programs/explosion_area.kimp`) on the generic impact entity: the game's range query (`forEachEntityWithFactionInRange`, every faction), then `applyDamage` and the debuff per target; a creature's parts (its weak spots, VFX links, hookshot anchor: child entities the query finds too) are not hit on their own unless they have health of their own, so the creature takes the one hit the game keeps per creature and blast; the look plays alongside as the carrier with a `WaitTime` past its life, so it never reaches its own hits | exactly `Radius` |

The carriers (only vanilla templates: colliders are shared resources, and a cloned template would crash a vanilla
client):

| `ExplosionLook` | Templates (radius m) | Its own crater (Kiln turns it off) |
|---|---|---|
| `Tnt` | `Explosion_Player_Tool_TNT_T1` (2.5), `_T3` (3), `_T4` (3.5) | yes |
| `Barrel` | `Explosion_Prop_Explosive_Barrel_Explosion` (5) | yes |
| `BombCrate` | `Explosion_Player_SmallBombCrate_StartcaveOnly` (8) | yes |
| `Fireball` | `Explosion_Player_Spell_Fireball_1` .. `_7` (2.6, 3.2, 3.8, 4.4, 5, 5.6, 6.2) | no |
| `IceBolt` | `Explosion_Player_Spell_IceBolt_1` .. `_7` (1 to 2.8 by 0.3; keeps its frost zone) | no |
| `Meteor` | `Explosion_Player_Spell_Meteor_Explosion` (3, lands after 0.5 s) | yes |
| `Mine` | `Explosion_Enemy_Scavenger_ProximityMine` (4) | yes |
| `None` | none: an exact blast with nothing to see or hear | |

`ExplosionLooks.DisplayName(look)` is the look's name for players ("TNT blast").

**What Kiln writes into the carrier** (configs by the program's own variable names, `ImpactConfigs`):
- `Damage1` = `spec.Damage`, **always**. An impact Kiln runs has no used item, and the game's TNT template has no damage
  of its own, so `RunImpact` of a TNT explosion alone hits for 0. The default `ExplosionSpec.DefaultDamage` is 150
  explosion and 40 fire (about a first-tier bomb); set `Damage = default` for a harmless blast. Explosion damage is
  multiplied by the target's `DamageSusceptibility_Explosion` (1.0 for 424 of 435 enemies, up to 6).
- **`DamageSetup`'s last four fields are whole numbers** (since 0.2.0-dev.32.37). The game's `keen::impact::DamageSetup`
  holds nine float32 (cut to poison) and then `woodDamage`, `stoneDamage`, `metalDamage` and `explosionDamage` as
  sint32. Kiln used to write all thirteen as floats, so `Explosion = 20` reached the game as 1,101,004,800 and killed
  in one hit (found by this lab); now `Wood`, `Stone`, `Metal` and `Explosion` are rounded to whole numbers on the way in
  (`RunImpact` configs, `ImpactStartingEvent.Set`, `DamageCall.Damage`, a `ref DamageSetup` of an `[ImpactNative]`
  method or a block's `Run` native built with this MDK) and read back as such (`ImpactDamageEvent.Damage`,
  `ImpactInstance.GetDamage`, a `DamageSetup` argument of an `[ImpactNative]` method). `Damage1` is in points, not
  factors: with no item behind the blast, `Explosion = 150` deals 150.
- `PushBackStrength` (`PushBack`, default `Small`), `hitReactionType` (`HitReaction`, default `Medium`), both by the
  game's enum names through kiln.types; `NoiseRange` (default 35, as the game's bombs).
- `DebuffType` / `DebuffDuration` when `Debuff` is set (a buff GUID; zero duration = the program's 12 s), or
  `DebuffId` (since 0.2.0-dev.32.37): the game's buff by its id, for the many buffs whose GUID nothing names. Set one,
  not both. The game's applyBuff finds a buff reference by its hash only, so Kiln writes the id's reference as
  `ApplyBuffById` does; an id the game's buff table does not have is refused (`ArgumentException`) when the table can
  be read (kiln.gamedata):
  ```csharp
  await Explosions.Explode(pos, new ExplosionSpec { Radius = 3f, Owner = player, DebuffId = GameBuffs.Ids.Burning_25e2886a,
      DebuffDuration = TimeSpan.FromSeconds(6) });
  ```
- `SpawnTemplate_Pre` = no template when the carrier's own child is a crater: Kiln digs its own (`Terrain`), or none.
- The friend filter (config `0x5bc6cb10`, the program's `impact_nodes.BoolValueNode::value`): off for
  `ExplosionTargets.Everyone` and for every unowned blast, back on for an owner's `NotFriends` on the carriers whose data
  turns it off (barrel, mine, crate). An impact without an owner has no faction, and the game's filter then lets
  nothing through (lab: an unowned TNT carrier hit neither Vukah, the same blast owned by a player hit both); that is
  why the game's own unowned blasts, barrels and mines, switch it off. So an unowned blast has no friends: it hits
  everything in reach.
- `Owner` becomes the impact's `ImpactHierarchy` root, parent and permission check (kill credit, faction, the game's
  same-root filter: the game's explosions never hit their own caster, so `HitsOwner` makes the blast exact). The exact
  program with an owner and `NotFriends` hits the owner's enemies (the game's `isEnemy`); without an owner, everyone.

**No falloff, no line of sight, no physics push.** Everything in reach takes the full hit, through walls, as with the
game's own bombs: the program deals one `Damage1` per target, and there is no raycast native (lab: two Vukahs 0.3 m and
2.0 m from a 3 m TNT blast's centre took the same hit). Knockback is the hit's
push-back; props and terrain get no impulse. Camera shake comes from the hit's weapon category and the caster's
sequence, not the explosion.

**The crater** (`spec.Terrain = new TerrainBlast(radius, strength)`) is a terrain blast at the centre, exactly
[`Terrain.Damage`](terrain.md#terrain-damage-since-020-dev3237) with the explosion's owner: Kiln's protection zones over its sphere
(`RespectKilnZones`, default true), `Build.Load` of the ground first, the game's `Base_Terraform_Explosion` impact with
the radius, the strength (`TerrainStrength`: `Tnt`, `TntT3`, `TntT4`, `Barrel`, `Meteor`, `Mine`, `SoftOnly`, or your own
five numbers, not all 0) and the kind written in, and `Build.Keep` when `Keep`. `ExplosionResult.Terrain` is its result. A player
owner's crater obeys that player's base rights (the game's own check); an unowned crater digs through bases, as a
barrel's does, but no Kiln zone lets it in.

**Limits.** `Radius` 0.5 to `Explosions.MaxRadius` (8 m; up to `LargeRadiusLimit`, 16, with `AllowLargeRadius`).
Per mod and server step, `ExplosionsPerTick` (16) explosions and `TerrainBlastsPerTick` (8) craters start; the rest wait
their turn in order, `QueueLimit` (256) each, then `TerrainRefusal.Budget`. A crater costs about r³ cells at 0.5 m
(2.5 m: about 520 cells, 8 m: about 17,000). Each blast is one impact entity (never saved, gone after 1 to 3 s).

**Lab** (`mods/tests/explosions-test`, `run.sh`: a lab bot as the anchor, server 27235125, 30 PASS): a 3 m `Tnt` blast
used `Explosion_Player_Tool_TNT_T3` (the game's program `80a2448f` ran), hit two Vukahs 0.3 m and 2.0 m from its centre
for 20 each (`Damage = { Explosion = 20 }`; owned by the bot, the hits were credited to it), and its crater dug;
a 2.5 m carrier missed a Vukah 4 m away that an exact 5.5 m blast hit; `Terrain.Damage` dug with the game's answer seen;
Kiln's zones refused unowned blasts (below and [gameplay.md](gameplay.md)).

**The low-level way** (what Explode builds on; any mod API since 0.2.0-dev.27):
```csharp
EntityId boom = await Abilities.RunImpact("Explosion_Player_Tool_TNT_T1", pos, new ImpactOptions
{
    Root = player,                                                          // EntityId.None = unowned
    Configs = new ImpactConfigs { ["Damage1"] = new DamageSetup { Fire = 40, Explosion = 150 }, ["NoiseRange"] = 35f },
});
```
Without `Damage1` it hits for 0; it digs the template's own crater (TNT T1: 2.5 m, unowned without `Root`).

## Summons (since 0.2.0-dev.32.37)
`Summons` (server only) keeps what a summon's caster is to it. Kiln takes a tracked summon away when its caster dies (the
game's dead state, `Combat.GetHealth(caster).Dead`) or leaves (`PlayerLeftEvent`), when the mod that tracked it unloads,
when the world ends (`ServerStoppingEvent`) and when its lifetime is over; and it counts them per caster and group for a
cap. A `SummonBlock`'s summons are tracked this way ([blocks.md](../modding/blocks.md#summons-caster-cap-and-lifetime):
`despawnWith`, `max`, `onMax`); a mod's own summons can be too:

```csharp
// tick thread: a skeleton of the caster's, three at most, gone with the caster or after two minutes
if (Summons.MakeRoom(caster, "skeletons", max: 3, incoming: 1, SummonOverflow.Refuse))
{
    var skeleton = await Spawn.Entity("Enemy_Vukah_Melee", where);
    Summons.Track(skeleton, caster, new SummonOptions { Group = "skeletons", Lifetime = 120 });
}
var n = Summons.Count(caster, "skeletons");        // any thread
var all = Summons.Of(caster);                       // oldest first, every group
```

| Member | What it does |
|---|---|
| `Track(summon, owner, options)` | Starts tracking (again: moves it to the new owner and options). `SummonOptions`: `Group` (default: the mod's id), `DespawnWith` (`Caster` default, `Never`), `Lifetime` (seconds). False for none, a player, or the owner itself. Tick thread. |
| `MakeRoom(owner, group, max, incoming = 1, onMax)` | A cap before `incoming` new ones: `ReplaceOldest` takes the oldest away now and is true; `Refuse` takes nothing and is false when they don't fit. Tick thread. |
| `Count(owner, group?)`, `Of(owner, group?)`, `OwnerOf(summon)` | What is tracked (null group: all). Any thread. |
| `Release(summon)` | Stops tracking; the summon stays in the world. Any thread. |
| `Despawn(owner, group?)` | Takes them away now, `Never` ones too. Tick thread. |

- **Groups.** A block's summons are in `"<mod>:<block>"` (`"<mod>:<block>/<path>"` for a summon elsewhere than the
  block's delivery), so `Summons.Count(caster, "my-mod:raise-dead")` counts a block's.
- **`Never`.** Kiln never takes them for their caster, mod or the world's end: tracking ends with the caster and they
  live on. A lifetime and a cap that replaces still take them; `Despawn` too.
- **New summons.** Since dev.32.38 a tracked `SummonBlock` creature belongs to its caster and counts toward the cap
  as soon as Kiln processes the spawn. The game can briefly report a new actor as dead while it initializes health.
  Kiln first checks for death on the following server tick. Direct calls to `Summons.Track` use the regular sweep.
- **Dead summons.** When the first check or a later sweep finds a summon dead, Kiln frees its cap slot and leaves
  the body to the game.
- **Cost.** One entry per live summon, gone with it (a summon destroyed by anything else is forgotten at the next sweep).
  A sweep about every 0.2 s looks at each summon once (is it there, is it dead) and reads each caster's health once. A
  summon whose id the game gave to another entity since (template and spawn time differ) is forgotten, never destroyed by
  mistake. In a hosted world the table and the native run on the server world's thread only.
- **Why not the game's link.** The game links a spawn to its parent with `DespawnLink`, which its sequence spawns set
  to the actor; an Impact program can only link a spawn to the program's own entity (`spawnEntity`'s `addDespawnLink`),
  and a delivery's entity ends with the delivery. The game's own cap (`SpawnLimit` pools on the template,
  `LimitedEntitySpawn` on the owner) has eight fixed pools with the game's limits. docs/re/abilities.md, "A summon's
  link to its caster". A summon a mod spawns itself with `Spawn.Entity` can carry the game's link instead (or as well):
  `SpawnOptions.Components` with `DespawnLink` `{parentEntityId = caster, despawnOnDeath = 1}` (8 bytes), which the
  game's `despawn_link` system then follows.
- **In a program.** `kiln.Summon` ([below](#kilnsummon-since-020-dev3237)) is how a block's program asks and hands
  summons over.

## Harvesting (since 0.2.0-dev.32.17)

`Harvesting.Hit(entity, player)` gives one plant, bush, tree, rock or ore vein a harvesting hit credited to a player, so
the game makes its own drops: the node's yield, the player's skill bonuses, regrowth where the game regrows, into the
player's backpack or onto the ground as the game decides (a felled tree falls). Kiln adds no loot. Pass a wild node or a
planted crop: Kiln hits the crop's current growth stage itself, so a mod never needs the game's entity names. Server
only (a dedicated server, or a game that hosts its world), tick thread. **Both methods throw
`InvalidOperationException` off the tick thread**, even when the capability is pending/off or the caller is a joined
client. Post to the tick thread with `Scheduler.Post`, as for `World`'s entity reads.

```csharp
var r = Harvesting.Hit(crop, player);           // HarvestResult
if (!r.Ok) Log.Info($"not harvested: {r}");     // Status + Reason
var t = Harvesting.TargetOf(crop);              // what a hit would land on, without hitting
if (t.Ok && t.Planted) Log.Info($"{t.DisplayName} is ready to hit ({t.Resource})");
```

| `HarvestStatus` | Meaning |
|---|---|
| `Ok` | The hit is on its way (the game applies it in its next step); `Impact` is the short-lived impact entity (none for a creature's or nobody's blow) |
| `NotHarvestable` | Nothing to hit: not a resource node, a creature, a crop whose current stage is not a node yet, one gathered by hand with E (use `Gameplay.Inject.Loot` for those), or, only while it has just appeared, a node with an inventory of its own such as a hazelnut or coffee tree with fruit (the game fills that inventory first, normally within a step, and pays for a hit from then on: ask again a step after the spawn; since 0.2.0-dev.33.31, before, `Hit` answered `Ok` then and nothing fell). From `HitWith` also: the two refusals under "By a creature or nobody, and without drops" |
| `NotLoaded` | The entity, or the crop's current growth stage, is not in the server world (from `HitWith`: or the creature said to have struck) |
| `WrongSide` | A game joined to a server: the server harvests |
| `Unavailable` | Capability `abilities.harvest` is off or pending; `Reason` says why. Returned on the tick thread rather than throwing for that state |
| `NotAPlayer` | The entity to credit is not a player in the game |

`HarvestResult` also gives `Target` (the entity hit), `Planted` (the target is a planted crop's stage: the crop given, or the stage given itself when [`Crops`](queries.md#crops) says it is one; false when `queries.crops` is off and Kiln cannot tell), `Resource`
(`Wood` or `Stone`: the game's kind; `Other` for a kind a game update adds), `Template`, `TemplateName` and the
never-null `DisplayName` / `DisplayNameSource`.

**What qualifies.** The game's resource nodes: every entity whose template has the game's `MiningNode` (534 templates
on server 27094742: trees, bushes, wild plants such as `Scatter_Loot_*_harvest`, rocks, clay and ore veins). A planted
crop is a growing plant whose `DynamicUpgrade.entityId` names its current stage; Kiln hits that stage when it is a node
(Aloe: `b_harvest_small`, `c_harvest`, `d_driedUp`; the seedling stage is gathered with E). Entities with `Actor` are
never hit, even the enemies whose templates also carry `MiningNode`. Which stage counts as ripe is the mod's choice:
an earlier node stage gives fewer drops.

**The hit.** Kiln's own Impact program
`managed/services/Kiln.Abilities/Harvest/programs/harvest_hit.kimp` (GUID `6b696c6e-6861-7276-8000-000000000001`,
embedded in Kiln.Abilities, registered in each world's ImpactRegistry on first use) runs through `RunProgram` at the
node with `Root` = the player and calls the game's `applyDamage` from the player at the node: blunt, wood, stone, metal
and explosion 100000 (a large hit intended to empty the node; the game's damage rules still decide the outcome), no
hit reaction, no push-back, attack category left unconnected (Other) and the game's `Skill` weapon category. Explosion
is a damage channel, not an area attack: the program calls `applyDamage` once with the resolved target, with no
collision search, radius or neighbouring-target loop. Kiln finds that category
in the game's item registry by its type name at run time (no GUID compiled in); Kiln's gem triggers skip a `Skill`
hit, so a harvest never fires them. The game's `mining_node_events` turns the resulting `HitEvent` into drops,
as for a player's swing. `RunProgram` also sets the impact hierarchy's permission-check entity to the player. Kiln
adds no separate ownership/base-protection bypass or check; unlike Auto Loot's surrounding selection loop, this API
does not exclude save zones or player-placed props. The calling mod chooses which nodes to harvest. Whether every
protected-base case matches a player's swing has **not been verified in game**. `Ok` means the hit was queued, not
that it was accepted or that drops appeared.
Evidence: [docs/re/combat.md](../../re/combat.md) "Resource nodes and harvest hits".

### By a creature or nobody, and without drops (since 0.2.0-dev.33.31)

`Harvesting.HitWith(entity, hit)` is the same hit with two choices: who strikes, and what it pays.

```csharp
var r = Harvesting.HitWith(tree, new HarvestHit { By = dragon, Drops = HarvestDrops.None });
if (!r.Ok) Log.Info($"not felled: {r}");
Harvesting.HitWith(tree, new HarvestHit());      // by nobody, with the game's own drops
```

`HarvestHit.By` is a player, a creature (a mod's own too) or nobody (the default, `EntityId.None`);
`HarvestHit.Drops` is `Normal` (the default) or `None`. The result reads both back (`By`, `Drops`), and every refusal
of `Hit` applies. What the game does:

| Struck by | With `Normal` | Counted for | Permission check |
|---|---|---|---|
| a player | that player's drops, as `Hit` | the player | the game's, for that player |
| a creature | the node's drops fall on the ground | no player | none |
| nobody | the node's drops fall on the ground | no player | none |

- **No player gets credit** for a creature's or nobody's blow: no XP, quest, statistic or skill bonus.
- **Nobody is asked for permission**, so such a blow also fells a tree inside a player's base. Where it must not, ask
  first, with the tree's position: is there a base ([`Bases.At`](stations.md)), or does a mod's zone forbid harvesting
  there ([`Gameplay.IsDenied`](gameplay.md), asked for `Gameplay.Unowned`, the actor of what no player did)?

  ```csharp
  if (World.Position(tree) is { } at && Bases.At(at) is null
      && !Gameplay.IsDenied(Gameplay.Unowned, at, GameplayActions.Loot, out _))
      Harvesting.HitWith(tree, new HarvestHit { By = dragon });
  ```
- **What other mods see:** `EntityHurtEvent` shows a game hit on the node with the creature as `Attacker` and `Source`
  (None for nobody) and no `OwnerPlayer` (a player's summon: that player), and can cancel it: the node keeps standing.
  A node that was never hit has no health yet, so `HealthBefore` is -1 there and no `EntityDamagedEvent` follows. The
  damage calculation events do not see it: the blow carries a fixed amount, not a weapon's damage.
- **A skill-point plant** teaches the one who harvests it, so only a player's hit takes it (`NotHarvestable` else).
- **`HarvestDrops.None`**: the node has no drops left when the blow lands, so nothing goes to a backpack or onto the
  ground, whoever strikes. Another hit on the same node in that moment gets nothing either. A node that still
  stands (the game or a mod's damage handler refused the blow) has its drops again within about a second. A node that
  breaks into random loot of its own (two ancient mining containers) is refused with `None`: that loot is not the
  node's drops.
- **Many at once:** a hundred trees in one step are fine. The game applies hits on about 250 different things a step and
  drops the rest (its log says "Too many Hit Candidates"), so spread more than that over several steps. A tree it
  dropped keeps standing.

A felled tree falls, sounds and grows again by the node's own data, as after a player's hit. Which way it falls comes
from the tree (its template's `Dissolve` and how it stands), not from the hit, so there is no direction to give. The
strike itself makes no sound and no sparks for a creature's or nobody's blow: play your own where it should be heard,
above all on the 47 nodes without a break effect of their own (32 stone, 15 wood, such as the
`Prop_Destructible_Resource_Stone_*` rocks), which may break in silence.

Entity ids are read afresh on each call, never cached as node classifications or growth stages. They identify what is
loaded **now**, not an earlier occupant of the same id; keep an `EntityRef` and check `IsAlive` before using a stored
id. `TargetOf` is not a reservation. A missing stage is `NotLoaded`, and a stage that is an Actor or not a node is
refused. A stale stage id reused for another eligible node cannot be distinguished by the bare `DynamicUpgrade.entityId`
alone; neither it nor the hit's target config carries a generation stamp. Despawn/reuse between queueing the impact
and its next-step execution remains unverified.

**Why not `Combat.Damage`.** A node has no `Health` component until its first real hit (its template has only
`Destructible`; the game adds `Health` when the first hit lands), so `Combat.Damage` finds no health and returns
`Dropped` before any game call, whatever the attacker, the damage or `AsGameHit`. Combat.Damage stays as it is.

**Capability `abilities.harvest`** (managed, session). On with what `abilities.buffs` needs (kiln.abilities' natives,
programs and instance hooks; kiln.spawn with components), kiln.players, kiln.world with template reads
(0.2.0-dev.32.9), kiln.types describing `MiningNode.resourceType` and `DynamicUpgrade.entityId`, kiln.assets'
resource reads, and the item registry's `Skill` category. Pending until a server world is here; `WrongSide` in a game
joined to a server; held (`SymbolMissing`) on a build whose types or item registry lack those parts, so a call answers
`Unavailable` instead of failing.

Unverified in game for `HitWith` (0.2.0-dev.33.31): all of it. What it does is read from the game's programs and
tested on a fake game: that a creature's or nobody's blow fells a node and pays onto the ground, that `None` pays
nothing, how the fall looks and sounds, and that the tree grows again.

Unverified in game for 0.2.0-dev.32.17: no lab run of Kiln's own program (the same hit as Kiln Auto Loot's smash,
proven in game, and Archer's Aloe test with it); `DynamicUpgrade.entityId` is read from the game's reflection, not
observed live.

## Sequences with a used item (since 0.2.0-dev.33.3)

A sequence whose events consume an item (a bow shot's `SpawnEntityEvent` takes one of the arrows, a potion's takes the
potion) reads the trigger context's used item without a check; `PlaySequence` has no item, so it refuses such a sequence
(the log names the event). Ask S gives it the actor's own items:

```csharp
var bow = new SequenceItem(bowSlot.Slot, bowSlot.Item);        // or SequenceItem.From(slot) from Items.Read(villager)
var arrows = SequenceItem.From(arrowSlot);
SequencePlayResult r = Abilities.TryPlaySequence(villager, bowShot, SequenceOptions.Default with
{
    UsedItem = bow,            // the trigger context's usedItem: the weapon
    Ammunition = arrows,       // its usedAmmunition: what the shot spawns and takes one of
    UsedItemPaysCost = false,  // true: the used item is the cost item too, its PayUsageCost paid from his attributes
});
```

- **Checks, before anything changes:** the used item must take ammunition of the ammunition's type (`ammunitionType` in
  the game's data: a bow takes `Arrow`), the ammunition must be `Ammunition` of that type, and a used item that takes
  ammunition with a sequence that consumes needs `Ammunition` (else the consume would take the bow). An item the game's
  data cannot describe is refused (fail closed). Then kiln.abilities checks both slots against the actor's own
  inventories at the call (a villager's own 8 slots: `Items.Read(villager)`, `Items.Give(villager, ...)`), starts the
  sequence and writes the items into its trigger context.
- **`TryPlaySequence`** says what happened (`SequencePlayResult`): `Started`; `Refused` (the log says why);
  `NotOwnSlot`, `EmptySlot`, `OtherItem` and the same three for the ammunition; `Dead`; `Busy` (a trigger already waits this
  step); `NotPlayed` (no Actor/ActorInput, unknown sequence); `ServerOnly` (a joined client); `CostRefused`
  ([below](#costs-for-villagers-and-creatures-since-020-dev333)). `PlaySequence(actor, guid, options)` is true for
  `Started` only.
- **What the game does then:** the shot spawns the arrow's own projectile and takes one arrow from that slot; an arrow
  taken out since the call is the game's own clean failure (no spawn). Server (the host of a hosted world), tick thread,
  between steps.
- **The item as the game gives it (since 0.2.0-dev.33.17, kiln#339, thanks cykel-far):** the trigger context gets the
  whole item instance and the item's entity tags, players and villagers alike, as the game's own attack does:
  - `usedItem.pide` and `stateMask` (and the cost item's and the ammunition's) from the slot: a weapon's damage reads its
    level through its item entity, so a sword without it hit as level 1 (32 instead of 139).
  - `entityTags` from the item's own data: the entry of `ItemInfo.sequences` that plays the sequence gives its
    `combinedEntityTags`, which an attack's hit events require (without them the sword's `LightChain1` hit nothing).
    Several entries for the sequence: one without a special interaction first (a plain press, as the game's own attack;
    not the watering can's "use on a prop" entry), then the least demanding (fewest requirement bits and skill gates),
    then the first (the sword's plain Primary entry, not its airborne Heavy one). For a standing actor this is the entry
    the game itself picks, on every item; an airborne or dodging actor's own attack can use a more specific entry, and
    Kiln still gives the standing one's tags. With `Ammunition`: the ammunition's entry first, then
    the weapon's, and the weapon's equipment tag first, as the game's ranged trigger does (the bow shot gets the bow's tag
    and the arrow's, the one its arrow spawn requires). No entry for the sequence: a combo follow-up gets the tags of the
    entry for the trigger that hands over to it (LightChain2 and 3 get the Primary entry's, as the game copies a press's
    context into its follow-up). None of those: no tags, as before. What depends on the player's state and input (the
    game's extra player tags, the ranged state and chain-variation tags) is not added. Details and addresses:
    docs/re/abilities.md "The entity tags of an item's trigger". A mod that wrote these fields itself can stop; writing
    them again after `Started` still works.
  - Clients need nothing more: hits are the server's, and the game sends the playing sequence's tags to every client
    with the rest of the actor's state.
  - A live edit of an item's sequences (the registry's `items.ability`, for one) counts from the next call. A change to
    a combo's follow-ups inside the sequences themselves counts from the next world.
- **Not proven yet [real-client check]:** the arrow spawn with the tags above is read from the game's data, not seen in a
  villager's shot yet (docs/re/villager-ranged.md §5). The pose: the villager graph has no bow states (villager-combat.md).
- No "animation only" option: a sequence cannot lose its spawn events safely (docs/re/villager-ranged.md §5).
- C: `sequence_play_used(KilnSequenceUse*)` (kiln_abilities.h, after `impact_self`).

## Costs for villagers and creatures (since 0.2.0-dev.33.3)

A player's own use pays from his items and attributes the game's way. For an actor that is not a player:

- **Sequences** (`PlaySequence`, `TryPlaySequence`, a villager's chosen attack): with no cost item the game's
  `PayUsageCost` pays nothing; the items a shot consumes are the ones the caller gave. `SequenceCostEvent` (cancelable,
  tick thread, only while subscribed, never for players) comes first: `Actor`, `Sequence`, `DisplayName`, `Consumes`,
  `PaysUsageCost`, and `Options`, which a handler may set (another of his own slots as `Ammunition`, `UsedItemPaysCost`
  off once it paid the item's costs itself; checked again as a caller's are). `Cancel()`: nothing plays and nothing
  changed (`SequencePlayResult.CostRefused`; a chosen attack is skipped). `WhenStarted(action)`: the action runs only
  once the sequence started (as the calling mod, right after the start), never for one that did not play (a later
  handler refuses, the items are refused, he is busy or dead): check in the handler that you can pay, pay there. No
  handler: the options as given. Kiln never picks an inventory. Filter by actor:
  `Events.On<SequenceCostEvent>(handler, EventFilter.ForEntity(villager))`.
- **Registered abilities** (`Abilities.Cast`, `VillagerAttackChoice.Ability`): `AbilityCastEvent` as for players; the
  ability's `CastSequence` gets no `SequenceCostEvent` (the cast's cost is settled once, there). A
  villager has no mana, so an ability with a mana cost is refused for him unless a handler pays it from a source of its
  own and sets `Cost = AbilityCost.None` (or cancels: the cast is refused, nothing paid).

```csharp
Events.On<SequenceCostEvent>(e =>
{
    if (!companions.Contains(e.Actor) || !e.Consumes) return;
    if (QuiverOf(e.Actor) is not { } arrows) { e.Cancel(); return; }  // out of arrows: no shot
    e.Options = e.Options with { UsedItem = BowOf(e.Actor), Ammunition = arrows };
    e.WhenStarted(() => CountShot(e.Actor));                          // only for a shot that started
});
```

## Using an item (since 0.2.0-dev.30.3, mod API 0.2.13)

`Abilities.UseItem(player, slot)` makes a player use the consumable in one of their own slots the way the game does
when they use it from the hotbar (GitHub issue #110, thanks Fuzen777). It is the answer to "eat this for the player":
`PlaySequence` refuses every food and potion sequence (it has no used item to give), and `ApplyBuff` applies the bare
buff type, while 148 foods and drinks share 16 buff types and the numbers (+40 max health for 20 minutes) are the
item's own `impactValues`, which the game copies into the buff only when the buff knows the used item.

```csharp
// a mod that lists remote chests: move one mushroom into the backpack, then eat it
var moved = await Items.Move(chest, chestSlot, player, count: 1);
if (moved.Succeeded && moved.Changes.Count > 0)
{
    var r = Abilities.UseItem(player, moved.Changes[0].To);   // ItemUseResult.Started: the game eats it
    if (r != ItemUseResult.Started) Log.Info($"not eaten: {r}");
}
```

What happens is the game's own code from the trigger on (docs/re/player-state.md "Eating, drinking and other
consumables"):

1. Kiln.Abilities reads the slot (`Items.Read`), finds the item's own sequence in the game's data (`ItemInfo.sequences[]`
   triggered by `Primary`, the one a hotbar use plays: `UseItem_Food_Buff`, `UseItem_Food_Liquid_Buff`,
   `UseItem_Potion_Health`, ...) and checks that it has an event that uses up the item (`ApplyBuffEvent`,
   `SpawnImpact`, `SpawnEntityEvent` with `consume`), or, since 0.2.0-dev.31.5, a `PayUsageCost` with `consume` when
   the item is its own cost item (below: the repair kit).
2. kiln.abilities' `item_use` checks the slot against the player's inventory tree (kiln.items), the item in it, and
   the player's states (reflection: `Actor.currentState`, `Actor.sequenceRuntimeId`, and no trigger already waiting
   in `ActorInput.triggerContext`), then calls the game's `TriggerSequence` (0x369d0) with the
   sequence and trigger `Primary`, and writes the slot and the item into `ActorInput.triggerContext.usedItem`, as
   `player_control_action_sequence` does for a hand use. Since 0.2.0-dev.31.5 it writes them into
   `triggerContext.costItem` as well, as the game's hand use does for an item sequence with no `costOverride`
   (`0x36b60`): the sequence's `PayUsageCost` events read the cost item, so they pay the item's own costs (a scroll's
   `ManaCost`) and, with `consume`, take the item from that slot. Since 0.2.0-dev.33.17 (kiln#339) the item instance
   (`pide`, `stateMask`) and the item entry's entity tags as well, as the hand use writes them ([Sequences with a used
   item](#sequences-with-a-used-item-since-020-dev333); a Primary entry ranks first). `actor_simulation_start` takes it in
   the same step.
3. The sequence plays (animation, VFX, sounds; `NetworkActor` replicates it like any sequence). At its consume event
   (0.05 s for drinks, 0.4 s for food, 0.3 s for potions) the game's `actor_apply_buff` removes one item from that
   slot in an inventory transaction and applies the buff with the used item, so the buff entity gets the item's values
   and time; potions go through the spawn path the same way. A rollback leaves both the item and the buff.

So everything that applies to a hand use applies: `PlayerConsumeEvent` fires and can cancel, a block's `CanEat`
refuses, `PlayerConsumedEvent` says when the item went, creative mode's keep-consumables rule keeps it, and a heal
some foods add (`UseItem_Food_Heal_Buff`) happens. Nothing is taken at the call.

| `ItemUseResult` | When |
|---|---|
| `Started` | the sequence is triggered; the item goes at its consume event |
| `NotConsumable` | the item has no Primary sequence, or that sequence uses up nothing (weapons, tools, materials), or only its `PayUsageCost` would and the item cannot be its own cost item (a staff's spell, an entry with a `costOverride`, a kiln.abilities older than 0.2.0-dev.31.5) |
| `NotOwnSlot` | the slot is not in the player's own inventories (backpack, hotbar, equipment), or they have none |
| `EmptySlot` | the slot holds nothing |
| `SlotChanged` | the slot held another item at the native check than at the managed read |
| `NotAPlayer` | not a player character (its inventories are not a player's, or it has no Actor / ActorInput) |
| `Dead` | `StateFlag.Dead` |
| `NotReady` | not `StateFlag.IsReadyForGameplay` (joining, loading the terrain, respawning) |
| `Busy` | a sequence plays (an attack, another use, an emote, a dodge), a trigger already waits for this step (a second `UseItem` or a `PlaySequence` on the same player in the same step, or one the game queued), or one of `Spawning`, `Sleeping`, `Sitting`, `PlayingInstrument`, `Climbing`, `ClimbingTransition`, `Attached`, `AttachedToHook`, `HangGliding`, `HeadDiving`, `IsFishing` |
| `ServerOnly` | no server world in this process (a joined client) |

### Which uses `UseItem` covers (the game's data, server build 26430253)

Counted from the game's own data (every `ItemInfo` and the sequence `UseItem` picks for it: the first entry triggered
by `Primary` with no requirements, else the first `Primary`; 4,268 items, 2,609 with a Primary sequence). GitHub #118,
thanks Fuzen777.

| What the sequence does | Items | `UseItem` |
|---|---|---|
| an event with `consume` uses up the item: `ApplyBuffEvent` (food, drinks, bandages, buff scrolls), `SpawnImpact` (health potions, healing food, the Meteor Shower scroll), `SpawnEntityEvent` (mana potions, fish dropped into the world, the Fire Wisp and Experience scrolls, grenades and other throwables) | the consumables (docs/re/player-state.md lists them) and throwables | `Started` (since 0.2.0-dev.30.3) |
| only a `PayUsageCost` with `consume` uses up the item | `Consumable_RepairKit_T3` (`UseItem_Consumable_RepairKit`: `PayUsageCost` at 0.07 s, then `RepairAllItems` 8 % six times up to 4.3 s), the only one | `Started` since 0.2.0-dev.31.5 |
| a `PayUsageCost` with `consume`, but the item is ammunition | 102 spells (`Ammo_*_Spell_*`: their Primary sequences are the staff casts, `Attack_Player_Staff_*`), one of them a `_Test_` spell that also has a consume event | `NotConsumable` (a cast needs the staff, which passes the spell as ammunition); the `_Test_` spell stays `Started` through its consume event, without the cost item |
| an event with `consume`, on items that are no consumables | 46 arrows (`Attack_Player_Ranged_Bow_Shoot`), the two Fog Meteor spells (`Attack_Player_Staff_FixedAnim_Meteor_AOE`), two baits (`UseItem_Drop_FoodBait`), 27 voxel brushes (`Building_VoxelBrushInstance_Place`: `PlaceVoxelObjectEvent`) | `Started` through that event, as since 0.2.0-dev.30.3; ammunition and baits without the cost item. What a bow shot or a staff cast does with no weapon in hand was not tested |
| nothing uses the item up | weapons, tools, building pieces, materials | `NotConsumable` |

**The cost item.** For every use it starts (no vanilla Primary entry names a `costOverride`, and the item is no
ammunition), `UseItem` makes the item the trigger context's cost item, as the hand use does. What changes with it:
- the repair kit is taken by its own `PayUsageCost` (one per use) and repairs the player's gear as from the hotbar;
- the items that have a consume event and a `ManaCost` of their own pay it when their `PayUsageCost` (consume off)
  runs, as for a hand use: the scrolls (Prayer of the Flame 55, Prayer to the Vukah 55, Meteor Shower 80, Fire Wisp
  80) and the mana grenades (Necromancer Grenade T2 to T6: 30, 60, 90, 120, 150; Critter Crawler Bomb 95; Shroud
  Pheromone Grenade 56). Up to 0.2.0-dev.31.4 they cost no mana through `UseItem`. Kiln does not check the player's
  mana before the trigger (the hand use's input gate, `0xb1410`, is not traced), and the game's payer does not refuse
  either: with 5 of 100 mana a Prayer of the Flame through `UseItem` was `Started`, the scroll was taken and its use
  ran, and mana went to 0 (lab, 2026-11-25). A mod that wants the hotbar's "not enough mana" should compare
  `Abilities.Attributes.Get(player, AbilityResource.Mana)` with the item's `ManaCost` before it calls `UseItem`.
- food, drinks and potions have no `PayUsageCost`: unchanged.
An entry with a `costOverride` (only a mod's data can have one: the hand use then pays with that other item) gets no
cost item from `UseItem`, so it is used as in 0.2.0-dev.30.3 when it has a consume event, and is `NotConsumable` when
only its `PayUsageCost` would take it. With a kiln.abilities older than 0.2.0-dev.31.5 (it refuses the flag) the
repair kit is `NotConsumable` (started without its cost item it would repair and never be taken) and a scroll is used
without paying its mana, as before; kiln.log says so once.

- **No cooldown code.** The game has no cooldown system for players (docs/re/abilities.md: "No player cooldown system
  exists"); what plays as a cooldown is the use's own sequence, so a second use while the first plays is `Busy`.
- **No "full" code.** Whether a fifth food fits, or what a food of a buff the player already has does, is decided by the
  game's own buff code after the trigger, exactly as for a hand use; Kiln does not guess it in advance.
- **The busy states are Kiln's choice.** The gate the game's input path checks before a hand use (`0xb1410`) is not
  traced, so Kiln refuses a running sequence and the states listed above, and lets the game decide the rest.
- **Safety.** A consume event that runs with no used item takes the server down (the spawn path reads the item with
  no check). `item_use` therefore checks, in the same call that triggers, that the slot is the player's and holds the
  item, and Kiln.Abilities sends only the item's own Primary sequence. It runs only between steps (Pre or Post): inside
  a native handler or attachment the world's step runs, and the game's programs run on other threads beside it, so
  `actor_simulation_start` could take the trigger before the used item is in. If `TriggerSequence` or the write of the
  used item faults, the trigger is taken back (the context cleared as `actor_clear_input` clears it) and the call
  fails; a second use in the same step is `Busy` rather than replacing the first.
- Server, tick thread, between steps (a tick handler, an event handler, a scheduled task). In a native handler or
  attachment it throws `InvalidOperationException` (use `Scheduler.Post`). `KilnUnavailableException`: kiln.abilities older than 0.2.0-dev.30.3, kiln.items or
  kiln.gamedata not here, the game's data not loaded yet, or the build's reflection lacks the trigger context's used
  item or the state flags (`kiln.abilities: item_use is off: ...` in kiln.log, once). The test kit's kiln.abilities
  answers `item_use` as unavailable, like `sequence_play` (its `abilities.sequences` row is offline).
- C: `item_use(KilnItemUse*)`, appended at byte 312 (the table is 320 bytes; check `header.size`). `KilnItemUse`
  (48 bytes) takes the entity, the slot, the item expected in it and the sequence id, and answers `status`
  (`KILN_ITEM_USE_*`), the stack's `count` and the start's `trigger_time`. A C caller is responsible for passing
  the item's own sequence. `KILN_ERR_WRONG_THREAD` inside a Kiln native call (a sync native, an attachment, a wrap).
  `flags` `KILN_ITEM_USE_COST_ITEM` (since 0.2.0-dev.31.5) writes the slot and the item into `triggerContext.costItem`
  too; an older kiln.abilities answers `KILN_ERR_INVALID_ARGUMENT` for it, a build whose reflection lacks `costItem`
  `KILN_ERR_UNAVAILABLE`. Pass it for an item's own use unless its entry names a `costOverride` or the item is
  ammunition (`category` Ammunition, or an `ammunitionType` other than Invalid): a staff cast's `PayUsageCost` would take
  the spell, and the game's payer re-equips a spent ammunition stack (`0x93a5b0`), a path Kiln never starts.
- Tests: `native/services/abilities/tests/item_use_test.cpp` (the reflection paths against a fake kiln.types, every
  verdict, and `t_item_use` itself against a fake kiln.items, fake components and a fake `TriggerSequence`),
  `managed/tests/Kiln.Abilities.Tests/ItemUseTests.cs` (layout, answers, the sequence pick, the consume check; since
  0.2.0-dev.31.5 the paying PayUsageCost, the `costOverride` and ammunition rules, the cost-item flag, and an older
  kiln.abilities that never gets the repair kit started without it), and
  `mods/tests/playerstate-test` (lab: `NotReady` before the character is ready, then a mushroom eaten through
  `UseItem` with the count going down, `Busy` for a second use in the same step and during the use, the food buff, a health potion through the spawn path, `EmptySlot`, `NotConsumable` for a
  sword, `NotOwnSlot`). Lab-tested on 2026-11-21 (playerstate-test 146 PASS: the mushroom taken at the consume event, Busy on a second use, the health potion through the spawn path); the buff numbers and the client's buff bar are still on the client checklist. Since 0.2.0-dev.31.5 the same lab also uses a repair kit (`Started`, 3 to 2 at its PayUsageCost, still 2 after its 4.3 s of repairs), a Prayer of the Flame scroll (taken by its ApplyBuffEvent, mana 100 to 45: its `ManaCost` 55), the scroll again with 5 mana (`Started`, taken, mana 0) and a Fire Bolt spell (`NotConsumable`, nothing taken or played): 155 PASS, 0 FAIL on 2026-11-25. Whether the kit's repairs reach the gear's durability was not read in the lab (no durability read in the test).

### A tool's harvest swing (since 0.2.0-dev.33.2)

`Abilities.HarvestSequenceOf(item)` answers the sequence the game plays when a player chops a tree or mines with that
item, read from the item's own `sequences` as the game has them now. A tool lists two sequences for its Primary trigger:
its combat swing, which requires `Combat_Target_Not_Static` (a target that moves), and its harvest swing. The answer is
the first Primary entry with neither that requirement nor a required skill, for an item that has such a combat swing;
anything else (a sword, a bow, a rake, food, an item kiln.gamedata does not know) answers null. It throws
`KilnUnavailableException` without kiln.gamedata or before the game's data is loaded (no server world yet).

| Item (tier 1, server 27235125) | Harvest swing | Combat swing (Primary + `Combat_Target_Not_Static`) |
|---|---|---|
| `Tool_T1_Axe_Scrap_Grassland` | `Mine_Chop_Tree_Interaction1` (`28897594-a5db-4198-920a-c361e6224a77`, id `0x62E3EC63`) | `Attack_Player_2H_Tool_Combat_Chain_1` (`673a64e1-…`, `0x38C582A0`) |
| `Tool_T1_Pickaxe_Scrap_Grassland` | `Mine_Terraforming_Ore_Interaction_StoneMining` (`4a4d7893-aa27-4be7-8972-dbf296cd59c3`, `0x6BC5D8B1`) | the same |

Other tiers answer from their own data: in a lab (12-14, server 27235125) the T7 `Tool_T7_Axe_Celesthium_Ancientlands`
and `Tool_T7_Pickaxe_Celesthium_Ancientlands` answered the same two swings as T1. The game also has
`Mine_Chop_Tree_Interaction2` and `…3`. The swing is only the animation: it harvests nothing by itself.

**On a villager.** The game's villager graph has no harvest states. Since 0.2.0-dev.33.3 Kiln merges the player's
harvest states into it with his combat states ([the harvest swing](villager-moves.md#the-harvest-swing)), in a start
where a mod's `VillagerCombatBlock` gives villagers a combat body. The 39 villager templates on the player's skeleton
share that one graph, so in such a start every one of them has the states, not only the villagers with a combat body.
The December 14 lab (server 27235125) saw `Mine_Chop_Tree_Interaction3` change the server's animation state.

Since 1.0, play the axe or pickaxe sequence returned by `HarvestSequenceOf` directly on a villager.
Kiln supplies `Grounded` for the axe's first two chops and asks the animation service to hold `MineOre`
for the pickaxe. It releases what it added on completion, interruption, death, removal or a dropped trigger.
These are animation calls. Use `Harvest` separately for the blow. The new swings still need a client viewing test.

A 1.0 server sends the game's usual states. A [33.x client with the matching merge](villager-moves.md#playing-across-versions)
can show those swings. It lacks the moving pickaxe overlay.
Joining a 33.x server with a 1.0 client leaves the old server's trigger rules in force.

In 0.2.0-dev.33.2, and in a start without combat bodies, his graph has none of these states and nothing animates. To play a
swing on a villager, a creature or a player:

```csharp
var item = Content.Items.Get("Tool_T7_Axe_Celesthium_Ancientlands");   // or the ItemId a slot holds
if (item != null && Abilities.HarvestSequenceOf(new ItemId(item.Id)) is { } swing)
    Abilities.PlaySequence(player, swing);
// by name, without the item: Content.Sequences.Get("Mine_Chop_Tree_Interaction1")?.Guid
// a villager: the chop that does not require Grounded
if (Content.Sequences.Get("Mine_Chop_Tree_Interaction3")?.Guid is { } chop)
    Abilities.PlaySequence(villager, chop);
```

`PlaySequence` plays the animation and its effects; there is no used item, so it harvests nothing by itself
(`Harvesting.Hit` does). The rule (which of the Primary entries) is `HarvestSwing.cs`; its tests are
`managed/tests/Kiln.Abilities.Tests/HarvestSwingTests.cs` (the T1 axe, pickaxe and sword entries as the game has them).
### Applying a buff with a catalog item (since 0.2.0-dev.32.23, mod API 0.2.47)

`Abilities.ApplyBuffWithItem(target, buffGuid, itemId, duration?, source)` and the appended native
`kiln.abilities.buff_apply_item(owner, target, buffGuid, itemId, durationNs, source, &impact)` connect the game's
`applyBuff` native's fourth argument (`ItemId`, 4 bytes). This is **not** an inventory use: it neither consumes an
item nor invents a used-item trigger context. The item must exist in the native catalog. A zero duration uses the
item/type default; a positive duration overrides it. Source defaults to target and becomes the impact root.

Server tick only, outside programs/native callbacks. Capability `abilities.buff_item` requires the qualified VM
program/instance/native hooks, reflected ItemId, the registered five-argument native, owned spawn-time components,
item catalog and a loaded server Impact registry. Missing dependencies publish a reason; a waiting registry is
Pending. Existing APIs and native table slots are unchanged; this slot appends at byte 320 (table 328 bytes).

Success returns the transient **impact**, not proof a buff applied: the game still checks faction, slots and type.
Native callers can read instance variables 3 (Applied) and 4 (Done), then inspect the target's buffs. The impact
keeps those flags readable for 30 steps and self-destructs; the EMF adapter polls and destroys it after reading.
Unknown items/targets refuse before spawning. Failed overrides destroy the unused impact. Native output is cleared
on every refusal. No new public game-thing record is introduced.

Host fixtures verify the production request, actual program bytes through the native verifier, the copied ItemId,
duration and owner/source, refusals and cleanup. The thin managed wrapper compiles and its validation is tested.
Real food effect lines, duration, saves and replication have **not** been observed in this lane; the VM argument's
shape is supported by the native catalog and the static native trace in [abilities engine notes, section 13](../../re/abilities.md).

## Spell combat preview (since 0.2.0-dev.32.1)

`CombatPreview.PreviewSpell` says what a cast of a spell with a given **owned staff** would deal, the staff substituted
into one snapshot of the caster's gear, talents and effects, without casting, equipping, paying, spawning an impact or
advancing anything (GitHub issue 166, thanks **Enhok**). A context revision keeps a stale preview from being shown as
current. Kiln gives a number only for what it has mapped from the game's own code; every other metric is a **gap** with
its reason, never an estimate.

```csharp
var ctx = CombatPreview.Context(player)!;                  // the revision of the worn gear, held item, talents, effects
var p = CombatPreview.PreviewSpell(player, staffRef, fireball, 0, SpellTargetProfile.Neutral, ctx.Revision);
if (p.Status == SpellPreviewStatus.StaleContext) ctx = CombatPreview.Context(player)!;   // p.ContextRevision is the new one
else if (p.Ok)
{
    label.Text = $"{p.BaseHitDamage.Value:0} {p.BaseHitDamage.Unit}";                  // "108 damage points per hit"
    critLabel.Text = p.CritProbability.Known ? $"{p.CritProbability.Value:P0}" : "-";  // a gap: NotMapped, Why says why
}
```

| Member | Side, thread | What |
|---|---|---|
| `CombatPreview.Context(actor)` → `CombatPreviewContext?` | `[ServerOnly][TickThreadOnly]` | `Revision` (64-bit) of: each worn item (its entity, stamp, level, unlocked enhancements, gem), the held item, the unlocked talents (node and level: talents re-spent with the same points are another revision), the effects on the caster (buff and level). Null for an entity that is not a player character |
| `CombatPreview.PreviewSpell(actor, staff, spell, spellRank, target, expectedContextRevision)` → `SpellCombatPreview` | `[ServerOnly][TickThreadOnly]` | the preview; a refusal is a result: `StaleContext` (with the current revision), `StaleStaff` (the ref names no item or another one now), `NotOwned` (not in the caster's inventories or storages), `NotAStaff`, `NotASpell`, `NotAPlayer`. Auto-resolves unlocked perks for an owned spell in the spell slot, backpack, or a mod storage (`Items.RegisterPlayerStorage`) when all owned copies agree |
| `CombatPreview.PreviewSpellInstance(actor, staff, spell, target, expectedContextRevision)` → `SpellCombatPreview` | `[ServerOnly][TickThreadOnly]` | same read-only preview taking an owned spell's `ItemInstanceRef` (equipped, in backpack, or in a mod storage), using its exact `Level` and `PerksUnlocked`; refuses a stale spell ref with `SpellPreviewStatus.StaleSpell` (or `NotOwned` / `NotASpell`) |
| `SpellCombatPreview` (`IKilnResult`) | value | `HitDamage` (per kind), `BaseHitDamage`, `CritProbability`, `CritFactor`, `CritDamage`, `ExpectedDamagePerCycle`, `CastInterval` (each a `PreviewValue`: `Value`, `Unit`, `Gap`, `Why`; since 0.2.0-dev.32.26 `Min`, `Max`, `HasBounds` for proven bounds on gaps), the staff's and spell's levels and powers, their names (`DisplayName`, `DisplayNameSource`), `Effects` (every input: `Included` or named as left out, with `DisplayName`); since 0.2.0-dev.32.25 `Hit`, `HitMax`, `CritDamageMax`, `HitsPerCast`, `ChargeTime`, `FireTime`, `DamagePerSecond`, `Applied` (below) |

What the preview maps:
- **The hit's damage per kind**, as the game writes a cast's `Damage` config (docs/re/abilities.md section 2): the staff's
  power at the staff instance's level plus the spell's power at its level (`spellRank`, 0: the spell item's own), each
  `int(int(10 x 0.15 x level + 10) x dmgMod x speedMod)` (Kiln.Content's damage solver, `GearStats.PowerAt`), times the
  staff's shares, then those of the staff's **unlocked** simple damage perks in slot order, then the spell's
  (docs/re/creatures.md section 16: the game adds cut to poison from each unlocked perk of the weapon used, never healing
  or the whole-number kinds). Two instances of one staff model with different unlocked perks give different numbers.
- **A healing spell** (no hit kind, healing only): the damage metrics are `NotApplicable`.
- Since 0.2.0-dev.32.25: the hit, the critical hit, the hits per cast, the cast times and the effects the hit puts on
  (below).

### The hit, the critical hit, the cast times and the effects (since 0.2.0-dev.32.25)

The preview now runs the rest of the game's damage code (`ApplyDamage`) on the hit, against the neutral target, with the
caster's own attributes and the previewed staff swapped in. The new members are normal API since
1.0.0 ([analyzers.md](../modding/analyzers.md#kilnx034)); the older ones keep their names and meaning.

```csharp
var p = CombatPreview.PreviewSpell(player, staffRef, fireball, 0, SpellTargetProfile.Neutral, ctx.Revision);
if (p.Ok && p.Hit.Known)
    label.Text = p.HitMax.Value == p.Hit.Value ? $"{p.Hit.Value:0}" : $"{p.Hit.Value:0}-{p.HitMax.Value:0}";  // a bolt's spread: a range
foreach (var e in p.Applied)                                     // a burn, a slow: listed apart from the hit
    lines.Add($"{e.DisplayName}: {(e.Duration.Known ? $"{e.Duration.Value:0.#} s" : e.Duration.Why)}");
```

| Member | What |
|---|---|
| `Hit`, `HitMax` | one hit on the neutral target in damage points, without a critical hit. A hit with a random factor (a bolt's spread) gives its exact range: `Hit` at the lowest factor, `HitMax` at the highest; otherwise they are equal |
| `CritDamage`, `CritDamageMax` | the same hit when it is critical (`CritDamage` existed; it now has a number) |
| `CritProbability`, `CritFactor` | the chance of a critical hit (0 to 1) and its factor (both existed; they now have numbers) |
| `HitsPerCast` | direct hits one cast lands on one target: 1 for a projectile, or the explosion it ends in (an explosion whose damage call runs for every collision of a step, like Fireball's or Lightburst's, still lands one hit: see "How many hits a cast lands" below). Bounded zones (Blizzard, Fire Pillar, Lightning Ball) and multi-spawn casts (Meteor) stay gaps with proven `Min` / `Max` bounds |
| `ExpectedDamagePerCycle` | `HitsPerCast x ((1 - p) x Hit + p x CritDamage)` (existed; it now has a number when all its parts are known and nothing reacts to the hit; bounded zones, multi-spawns and random-spread bolts carry proven `Min` / `Max` bounds) |
| `ChargeTime`, `FireTime` | how long the cast charges and fires, in s: the larger of the staff's and the spell's time, times the caster's `RangedCombat_Spell_ChargeDurationMod` / `_FireDurationMod`, in the game's float steps |
| `CastInterval`, `DamagePerSecond` | gaps (exact timing depends on simulation step rounding and input timing); for non-channelled spells, `CastInterval.Min` is the proven lower bound `ChargeTime + FireTime` (non-channelled spells skip `FireEaseOut` and re-enter `AimAndCharge` after `Fire`) and `DamagePerSecond.Max` is the proven upper bound `(ExpectedDamagePerCycle.Value ?? ExpectedDamagePerCycle.Max) / CastInterval.Min` |
| `PreviewValue.Min`, `Max`, `HasBounds` | optional exact proven bounds alongside a `NotMapped` gap (null when no bound is proven) |
| `Applied` | `SpellAppliedEffect` per effect the hit puts on: `Kind` (`Periodic` damage, `Debuff`, `Buff` on the caster; since 0.2.0-dev.32.27 from the effect's own program, see below), `Duration`, and for periodic damage `TickInterval` and `DamagePerTick` (gaps, with the reason read from the program); `Id`, `DisplayName`, `DisplayNameSource` |

How the numbers are made:
- **The hit** follows the game's steps in float32: the hit's damage scaled by the attribute the spell scales with
  (Intelligence: `attribute x scale + 1`, the scale per point read from the game's balancing table, 0.05 today), the staff's weapon category
  (`WeaponCategoryDamageMod_Staff`) and the hit's attack modifier; then the caster's `DamageMod` and, for a magic hit,
  `MagicDamageMod` and the per-type magic mods; summed and rounded half away from zero, as the game rounds. Terrain mining
  damage (`Wood`, `Stone`, `Metal`) has 0 susceptibility on creatures and does not enter creature hits; `Explosion` damage
  (copied unscaled as int32 by `DamageWriter` / `0x9478d0`) has 1.0 susceptibility on the neutral creature and enters `Sum`
  unscaled (not multiplied by stats, damage mods or crit factor).
- **The critical hit**: the chance is `CritChance` plus `CritChance_Adder_Magic` for a magic hit, added in the game's order
  and clamped to 0 to 1; the factor is `CritDamageMod`. A hit that cannot be critical has `CritProbability` 0.
- **The staff and spell swap**: the caster's attributes are read as they are now. What the running held weapon (slot 0),
  any different running spell (slot 10), and—when swapping off a bow—any running arrow (slot 9) added is taken off by the
  amounts they stored, and what the previewed staff and non-running spell would add is put on by their start values; each
  change recalculates the attribute's group with the game's formulas. When changes to one group give different bits in
  different orders, the numbers that read it are gaps.
  - **Sheathed staff / bow held**: when a staff is sheathed (`equipmentImpacts[0]` and `[10]` cleanly empty) or a bow/melee
    weapon is held (`equipmentImpacts[10]` cleanly empty), Kiln does not refuse the caster; neither the sheathed staff's nor
    the inactive spell's perks are running in live attributes, so Kiln applies their unlocked perks on top of the caster's
    live attributes cleanly.
  - **Owned / unequipped spells and mod storages**: pass an owned spell's `ItemInstanceRef` (equipped, in backpack, or in a
    mod storage registered with `Items.RegisterPlayerStorage`) to `CombatPreview.PreviewSpellInstance` to evaluate its exact
    `Level` and `PerksUnlocked`. `CombatPreview.PreviewSpell` also looks up owned copies across the spell slot, backpack, and
    mod player storages and evaluates their perks automatically when all owned copies agree on `PerksUnlocked` (conflicting
    copies stay a gap naming `PreviewSpellInstance`).
- **Effects** are classified by the game calls their programs make: one that only changes attributes is evaluated, one
  that reacts to hits with damage of its own (a leech, a proc) leaves the hit exact but makes `ExpectedDamagePerCycle` a
  gap that names it, and one that changes the attributes in a way Kiln does not evaluate (a skill level, a branch, a native
  Kiln has not looked at) makes the numbers that read the caster's attributes gaps that name it. So does a talent, an
  effect on the caster, or a running effect of the worn gear or of the equipped spell that checks the held weapon, when the
  preview changes it. The worn gear's running effects (armour and accessory perks) are classified like the talents.

**The neutral target** is dry (not soaked), has no armour, no elemental/physical damage susceptibility (`Wood`, `Stone` and
`Metal` susceptibility is 0 on creatures; `Explosion` susceptibility is 1.0 and unscaled), no creature kind or faction, and no
combat flags: none of the game's target-side steps (the soaked critical bonuses, `DamageModAgainst_*`, susceptibility,
blocking) apply. It is touched by one collision of the damage entity per step: a target an explosion touches in two collisions
of one step would roll its critical hit and attack modifier twice, and the game keeps the larger hit, so `ExpectedDamagePerCycle`
is for one collision. A real target can take more or less.

**How many hits a cast lands** (`HitsPerCast`; proven from the game's hit code on server 27054986 and 27094742): the game
applies the hits of one impact to one target by the largest one per step (`combat/HitConclusion`, 0x199010 on both builds,
keeps the biggest health change of an impact on a target and drops the rest), inserts every applied hit unconditionally into
the impact's hit set (`0x194190 -> 0x9aafd0` on 27094742), and skips a hit when either `ignoreConsecutiveHits` is on
(`combat/AlreadyHit`, 0x9a69e0) or the collision stream passed through `filterConsecutiveHits` (`0x185b60 -> 0x9a69e0`).
So Kiln follows the damage call's control flow:
- **Zero-damage triggers** (`createDamageSetup` with all 13 channels constant 0 dominating `applyDamage`, such as
  `Base_Player_ApplyStaminaDamage_IntScaling` spawned by Lightning Ball to trigger a stun on stamina break) are ignored when
  a real health-damage site is present alongside them.
- **A call that can run again only in the same step** (the explosion of Fireball, Meteor and Acid Cone: a wait, one pass over
  the step's collisions, a wait, `DSELF`; Lightburst's four sites by faction, or ShockWisp's Normal/Stun/AlreadyStunned
  branches which differ only in target, hit reaction and AI noise range `args[8]`, so they are one site) lands **one** hit
  per target per cast. Only the sites of one entity are merged: each spawned entity is an impact of its own, so two entities'
  sites with non-zero damage are two hits (a gap), even with one program.
- **A call that can run again in a later step** (a zone: Blizzard, Fire Pillar, Lightning Ball) is a gap. A later step is a
  path through an `RVM`, or through a native that can make the entity wait (`destroyEntity`, which suspends, or a native
  tools/impact does not know, such as a Kiln or mod native, which may answer a step later); two sites of one hit that run in
  different steps count the same way. When either `ignoreConsecutiveHits` is on or `filterConsecutiveHits` filters the call's
  collision stream, the zone's re-hit timer (`clearConsecutiveHits`, 0x184430) forgets a hit once it is a timer old, so one
  target takes **at least 1 and at most `floor(lifetime / timer) + 1`** hits (`HitsPerCast.Min = 1`, `HitsPerCast.Max = 13`
  for Blizzard 4 or `17` for Lightning Ball 3 over 8 s with a 0.5 s timer), and how many depends on when it is in the zone
  and on the simulation's step length (a step is a varying number of the game's 1/60 s clock ticks), so there is no exact
  count.
- **A channelled spell** repeats inside Loop events of its cast sequence that stay alive while the cast is held: the number of
  hits depends on how long the player channels, and its period is the sequence's loop timing, which is not decoded.

**An effect's kind** is read from the effect's own program, not from the call that applies it: a program that deals damage again
and again in a loop is `Periodic` (Burning, the acid cone's poison cloud), one that does not is a `Debuff` (a slow) or, on the
caster, a `Buff`. An effect with no program of its own (its buff type's `impact` is empty; the rest of a buff type is effects,
sounds and a follow-up buff) cannot deal damage over time, whatever the hit hands it, so it is not periodic. When a hit applies
one effect with and without damage by a branch Kiln cannot decide, and its program cannot be read, the effect is not called
periodic and the reason says so. The ticks stay gaps: a tick comes at the first simulation step
after the program's wait, and the tick's damage goes through the hit formula for the attacker the program names (the effect's own
entity), whose attributes Kiln has not decoded the source of.

**Gaps** (each `NotMapped` with its reason, never an estimate; proven `Min` / `Max` bounds are set where decoded):
- a zone that can hit the same target again (`Min = 1`, `Max = floor(lifetime / timer) + 1` when bounded), a spell with
  damage sites that hit differently (e.g. Lightning Totem, whose `AlreadyStunned` branch omits `AttackCategory`), several
  spawns per cast (Meteor: `Min = 1`, `Max = 10`), a spawn of the spell's entity with a count range, a chance under 1, or a
  skill, tag or enemy-count condition, a cast that also starts other entities or impacts, a channelled spell, and a summon,
  totem or companion: `HitsPerCast`, and with it `ExpectedDamagePerCycle`;
- the average of a random factor with a real spread: `ExpectedDamagePerCycle` (`Hit`/`HitMax`, `CritDamage`/`CritDamageMax`,
  and `ExpectedDamagePerCycle.Min`/`Max` give the exact bounds; a factor whose two ends are equal, like the Fire and Ice
  Bolts' spread of 0, is no random factor and has a number);
- a hit category with melee, ranged, tool or skill-shot steps, a computed hit input (a damage, attack modifier or other
  input the program writes as it runs), a visceral hit, a weapon category the game does not list, or a damage config with
  healing (the game makes that a healing hit): the hit and the critical hit;
- `CastInterval` and `DamagePerSecond`: non-channelled spells skip `FireEaseOut` and re-enter `AimAndCharge` when `Fire`
  ends (`ranged_weapon::StateMachine::update`, `preview/CastReentry`), so `CastInterval.Min = ChargeTime + FireTime` and
  `DamagePerSecond.Max = ExpectedMax / CastInterval.Min` are exact proven bounds, while exact cycle time depends on
  simulation step rounding and input timing. Channelled spells (config `0xd2a76272` true, or `PlacedEntity == Empty` with
  sequence `SpawnImpact` loops) hold `Fire` and enter `FireEaseOut` on release, so both remain unbounded gaps;
- the wand config (0x1e8302eb) on the staff or the spell, or a spell whose ammunition type is not Spell: `ChargeTime` and
  `FireTime`;
- the ticks of periodic damage (`TickInterval`, `DamagePerTick`): the wait ends at a simulation step and the attacker's
  attributes are not decoded (reasons read from the effect's program);
- an effect, perk or gem Kiln cannot evaluate exactly, or an unowned/ambiguous unequipped spell with attribute perks: the
  numbers it touches, with its name in the reason.

**Per build.** The arithmetic the preview repeats is checked on each game build by two sigdb features:
`combat.preview_hit` (the crit and magic helpers, the attribute change, revert and recalculation, the formula interpreter,
and the damage writer including its unscaled whole-number tail and `DamageSetup` scale tail, with `combat.damage_calc`) and
`combat.preview_cast` (the cast builder and `ranged_weapon::StateMachine::update` Fire->AimAndCharge re-entry). On a build
where one is off, the numbers it covers are gaps that name the capability. Both are on for every supported build (servers
26430253, 27054986, 27094742; clients 26430625, 27054636, 27063612, 27093864).

**The context revision, form 2** (since 0.2.0-dev.32.25): `CombatPreview.Context`'s revision also hashes the raw values of
the attributes the preview reads (the damage, critical, magic, Intelligence, cast-time and weapon-category attributes, every
slot of their groups). A changed attribute, such as a potion running out, is a new revision; a preview against the old one
is `StaleContext`.

To read the parts of an actual hit, use [`Combat.OnDamageCalculated`](combat.md#damage-calculation) (since
0.2.0-dev.32.9, mod API 0.2.37); it is not a preview.

Where this differs from the issue's sketch: the class is `CombatPreview` in Kiln.Abilities (Kiln.Combat sits below
Kiln.Items and the registries it reads); `spellRank` is the spell's level; the target is `SpellTargetProfile.Neutral`
only; the revision is a hash of the context's canonical bytes (a collision could only let a stale preview through, nothing
is written). Host only: a joined client has no route (`[ServerOnly]`); a server-authoritative request is a later step.

Cost: one call reads the caster's 20 equipment slots, the held item, the talents and the effects, the staff's instance, the
item and perk entries of the content registries, the caster's attributes and the live instances of the held weapon's
programs; the game data it walks (the attribute table, item data, templates and programs) is read once and kept until the
content changes. Nothing per tick when nobody asks.

## Kiln natives and new programs
- **Managed natives**: `Abilities.Natives.Register(name, argc, handler)` → `"<modid>.<name>"`. The handler runs on the
  tick thread in the Pre after the ECALL (`NativeInvocation`: `Raw(i)`, `GetInt/GetFloat/GetEntity/GetBytes(i)`,
  `SetInt/SetFloat/SetEntity(i)` through the live instance, `Impact`, `Site`); its return value is pushed when the
  ECALL re-runs in the next step. Lab: `native Double(21) on impact 50331651 … site 0x7e570001` then `kiln.Log: … Out::value
  = 42` and `kiln.Signal tag 7 value 42`. A handler that throws completes the call with error 0x11 (the instance
  stops). `Abilities.Natives.Declare(fullName, argc)` lets a program that calls it pass the verifier first.
- **Synchronous natives** (since 0.2.0-dev.29, capability `abilities.natives.sync`, server only):
  `Abilities.Natives.RegisterSync(name, argc, handler)` → `NativeResult { Ok, Reason, Hash }`. The handler
  (`NativeSyncHandler`: `byte (ref NativeCall call)`) runs inside the program's ECALL, in the same simulation step, on
  the thread that runs `impact_simulation` (the server world's thread on a dedicated server, also in the lab's
  forced-parallel window); its return value is what the ECALL pushes. It reads and writes the arguments through the
  call (`GetU32/SetU32`, `GetFloat/SetFloat`, `VariableType`; `Bytes` for the registering mod); `CallOriginal()` throws
  (there is none). No tick-thread API in it, and it must not block: the whole server step waits for it. A sync native
  call over 0.2 ms is logged after it returns, for the first five such calls of the process (a handler's first call
  often is, while .NET compiles it); a handler still inside after a second is named by a watchdog thread while it is
  inside (`the handler of native <name> (owner <n>) has been inside for 1.0 s`), once per call. An exception answers
  0x11 (that instance stops with Error). When the mod unloads, its natives and attachments take no new call from the
  start of the unload, before its `OnUnload` runs, and the unload waits up to 2 ms for a call inside to leave. A call
  still inside after that holds the mod's `OnUnload` and the disposal of its resources back (kiln.log: `mod <id>: its
  unload waits: 1 call(s) still inside its native handlers (kiln.abilities)`); they run in the first Pre after the call
  left, never forced, and a reload's new load waits with them. A mod it depends on waits with it (`its dependent <id>
  still waits`): the deferred unloads keep the order of ordinary ones, dependents first. At shutdown the host waits 5 s,
  then skips the `OnUnload` and disposal of what still waits, dependents first, each named with what it waits for,
  rather than run them under the call. A waiting unload is not a pause: ticks, events and scheduled work still reach
  the mod while it waits; a shutdown that skips `OnUnload` also skips the disposal, so data a mod writes only in
  `OnUnload` may not be written; an `UnloadStarting` step (a service's) that never returns blocks the unload. What the native side retires (bindings, attachment
  sets) also stays until the calls leave. On a server none of this waits in practice: the unload runs in Pre or Post,
  when no `impact_simulation` slice runs. From then on its hash answers 0x1F. A game-state limit is `Ok = false`
  (Kiln's native slots used up: 3936 for every mod together; the name taken, a vanilla native's, or a hash of Kiln's
  own natives or routers), a bad name or argc `ArgumentException`, the capability off `KilnUnavailableException`. Since
  0.2.0-dev.32.37 the game's native registry does not limit them: a Kiln native takes no key of it ([below](#kilns-natives-and-the-games-native-registry-since-020-dev3237)).
  Registered before the server world exists (a mod's `OnLoad` at boot), a native is accepted and waits
  (`Abilities.Natives.StateOf(hash)`: `Waiting`), then is `Live` once the world is there. (Before 0.2.0-dev.32.37 the
  world's setup could refuse it for room: `Refused` and a `NativeRegistrationRefusedEvent`; neither happens now.) A
  taken-off native is `Dead`. Lab (`natives-only`): `PASS pass 1: sync native:
  a program's signal arrives in its start step (0 steps; the suspending native: 1)`, `PASS ... a loop over 5 targets
  with a sync native finishes in 1 step: 5 call(s), sum 10`, `PASS ... unload during a running cast: 0 calls after the
  Pre that removed it`, and since 0.2.0-dev.32.37 `PASS no key per native: 300 of 300 more sync natives Ok`. `Register` (one step later, on
  the tick thread) stays the tool for slow work and tick-thread API.
- **`[ImpactNative]` methods** (since 0.2.0-dev.29): a static C# method with typed parameters is a synchronous native;
  the build (Kiln.ImpactNatives) generates its thunk, its `RegisterSync` registration in the mod's first tick (a game
  client's main menu: since 0.2.0-dev.32.37 its types are declared there and the native goes into the core at the first
  step of a world it hosts, with the mod's other links; before, the menu refused it with "not on the tick thread"), its
  typed entry in the output's `impact/natives.json` and a `NativeRef` (`Natives.<Name>`). Types, diagnostics and the lab rows:
  docs/kiln/modding/impact.md. Its natives are listed with `Kind = Sync`; a generated registration waiting for its mod's
  first tick holds nothing of a mod whose load context has unloaded.
- **Attachments to the game's programs** (since 0.2.0-dev.29, capability `abilities.natives.attach`, server only):
  `Abilities.Natives.Attach(program, "getTransform", NativeStage.Before | Instead | After, handler, site, priority)` →
  `AttachResult { Ok, Reason, Handle }` (`NativeAttachment`: `State`, `Dispose()`) hooks one vanilla native's calls in one program (at one call site) without
  cloning the program: the registry keeps the game's own (`Programs.Info(id).FromKiln` stays false). The filter
  (program, site; 0 = any) is compared in native code, so other programs' calls never enter managed code. Every
  matching Before runs (highest priority first) and may change arguments, `CallOriginal()` or `Return`; then, if none
  answered, the one Instead for that native, program and site; then, if still undecided, the game's native, once; then
  every After (lowest first; `CallOriginal()` does nothing there). The stages share one call record. Dispose the
  handle to detach (from that Pre on the handler gets no call); a mod's attachments end when it unloads. `Ok = false`:
  program not loaded, site not found, a second Instead, no free Kiln slot. The rows `abilities.natives.sync` and
  `abilities.natives.attach` are decided before the mods' `OnLoad` (Kiln starts Kiln.Abilities right before it loads
  them), so the pattern is the contract's: `if (Capabilities.Is("abilities.natives.attach")) Abilities.Natives.Attach(...)`
  in `OnLoad` (mods/samples/FrostMark). On a game client `OnLoad` runs in the main menu, off the server world's thread:
  since 0.2.0-dev.32.37 an attachment, a wrap (`Natives.Wrap`, `Abilities.OnDamage`) or a native (`Register`,
  `RegisterSync`) made there is accepted and goes into the core at a hosted world's first step (`State`: `Pending`,
  `StateOf`: `Waiting` until then; a refusal then goes to the mod's log and `State` says `Off`); see
  [lifecycle.md](../modding/lifecycle.md#which-thread-runs-onload). Attached before the world has loaded its
  programs, the program and site are checked then (`State`: `Pending` until then); one that is not there is logged and
  stays off (`Off`). Attachments are checked again in the Pre after any program is registered (kiln.assets or
  `Programs.Register`), so one naming a mod's program that goes in later turns `Active` then (`attachment N on native
  0x… is on: program 0x… is in now`). Detached or unloaded: `Gone`. `Abilities.Status` counts them
  (`AttachmentsPending`, `AttachmentsActive`, `AttachmentsOff`). A game update that
  rebuilds a program changes its sites ("site not found"). `Natives.Wrap` and `OnDamage` are Before attachments on
  every call now (same order and behaviour; with an older kiln-abilities.dll they keep the global dispatcher). Only
  calls of a native are reachable: a point between two natives, or a program rewritten in memory, are not (they need
  registration of vanilla program ids, which `program_register` refuses). Lab: `PASS pass 1: Attach(0x7a120ee8,
  "getTransform", site 0xfcce4e0a): 1 call per cast, 0 for other programs ..., FromKiln False`, `PASS ... the thunk
  counter shows 0 managed transitions for non-matching calls`, `PASS ... stage order: Before x2, Instead, After, in
  recorded order`, `PASS ... a second Instead is refused`, `PASS ... site not found is Ok=false`, `PASS ... detach during
  a running cast: 0 calls after the Pre that removed it`; in `mods/tests/natives-gen-test`: `PASS an attachment made before
  the world to the cooked program: Pending at load, Active once the world's programs are in, 1 call when it ran`, `PASS
  an attachment to a program registered after the readiness check: Pending at load, Off at readiness, Active once the
  program went in, 1 call when it ran`.
- **The ECS bridge** (since 0.2.0-dev.29, capability `abilities.natives.ecs`, server only): inside a sync native's or an
  `[ImpactNative]` method's call, `NativeContext` reads and writes other entities through impact_simulation's own
  accessors, with its job's storage and tracker, so the save and replication see a write as the game's own:
  `TryRead<T>(entity, out value)` for the 21 types of its other_read list and the 72 of other_write (`Actor`, `Faction`,
  `Health`, `Mana`, `Stamina`, `Inventory`, `CurrentTransform`, ...), `TryWrite<T>(entity, in value)` for other_write;
  an attribute (`Health`, `Mana`, ...) then runs the game's formulas (read it, change its values, write it back). Any
  other type, an entity without it, or the bridge off: `false`, with no access. `Root` is the instance's
  `ImpactHierarchy` root, the entity `ImpactOptions.Root` or the game's cast gave it (none for an instance without a
  hierarchy, such as `Abilities.RunProgram` without a root); `Post(action)` queues work to the tick thread as the native's mod. A change raises one
  `ComponentWrittenEvent` per entity and component per step in the next Pre (first before, last after), `Writer`
  `"<modid>/native:<name>"`. The first Kiln native call of each server world checks its iterator against kiln.world's
  view of impact_simulation: kiln.log `impact_simulation's view (kiln.world, session N): ctx + tpl 1, read 6, write 1,
  singletons 21, other_tpl 4, other 93, events 2/14 (...); impact::ImpactSystem at qword 34 (+0x110)`, then the job's
  counts and the registry at that qword; a mismatch turns the bridge off for that world (the natives still run).
  **Its condition: impact_simulation runs serially on the server world's thread.** The game pins CHUNKED programs to the
  world's thread while a byte of the world's storage is set (copied from the world's config; it is set on every
  observed dedicated server, host and client); kiln.abilities reads that byte through sigdb (feature
  `abilities.ecs_pin`: the scheduler's compare at `storage + abilities/impact.pin`, 0x3d17f8 on both shipped
  executables) at the self-check and at every access, together with the calling thread. A cleared pin (the lab's
  `kiln/control/impact.unpin`, or a game update that unpins it) or a call off the world's thread switches the bridge off
  for that world (`impact_simulation does not run serially on the world's thread`, said once), and a build where sigdb
  does not resolve the pin has it off (`symbol-missing`); same-step natives go on either way. With the slices one after
  another on one thread, no two calls touch one entity at once; two workers on one entity are not handled, and need
  this condition. Limits that stay: a write that faults can already have changed state (the guard contains the fault, it
  does not roll it back; the bridge is then off for the world); the write-event queue holds 65,536 and an overflow means
  later writes raise no event (the writes stand); entity ids carry no generation (a reused id names its current
  occupant); a hand-written projection is checked only for its size (use the generated `Ecs.*` types); an attribute's
  eight-byte header cannot be changed (`TryWrite` answers false). The calls' data expires when the call returns. Lab (`mods/tests/natives-gen-test`): `PASS the self-check of the first
  native call`, `PASS TryWrite<Health> inside the native's call is seen by World.TryRead`, `PASS TryRead of a type
  impact_simulation does not declare for other entities returns false with no access`, `PASS one ComponentWrittenEvent
  per entity and component per step, on the tick thread`, `PASS NativeContext.Root is the instance's hierarchy root, as
  ImpactRef.Root reads it`, `PASS NativeContext.Post runs on the owning mod's tick`, `PASS TryWrite of an attribute keeps
  its header ... and the game's formulas run: Health set to <max + 100> reads <max>`, `PASS with the world's pin set (the
  game's default) every bridged call ran on the world's thread`; in abilities-test with `impact.unpin`: `PASS with the
  pin cleared, the ECS bridge is off for this world: 0 of 12 TryRead(s) answered ..., 1 kiln.log line(s) saying so`; and across a restart (a wall torch of the base, CurrentTransform 1/16 m up through a native; the
  first start writes it, a second start of the same lab checks it) `PASS after a restart, the CurrentTransform a native wrote through impact_simulation is in the save`. What the save
  keeps is the game's choice per component (`World.WriteInfo<T>().SaveTracked`: `CurrentTransform`, `Level`, `Fuel` yes;
  `Health`, `Comfort` no on a dedicated server): a write of an untracked component lasts until the world reloads.
- **Built-ins**: `kiln.Log(value)` (one kiln.log line) and `kiln.Signal(value, tag)` → `ImpactSignalEvent`
  (`Tag`, `Value`, `AsInt/AsFloat/AsEntity`, `Impact`, `Site`). Neither suspends. A signal's `Impact.Root` is read when
  `kiln.Signal` runs (since 0.2.0-dev.33.24), so a program that ends its entity in the step it signals (an area, a cone, an
  item's use, a projectile's hit) still names its caster; where the ECS bridge is off it is read in the next Pre, as before.
- **Programs**: ship them as kiln.assets resources (`assets/assets.json`, kind `resource`, type
  `keen::ImpactProgram`, mode `new`; `tools/impact` cooks them). Kiln keeps its own copy of each, whose calls of Kiln
  natives go through Kiln's routers (next section). The game fills its ImpactRegistry while the world
  loads (step 2 in the lab); kiln.abilities then verifies and inserts every kiln.assets ImpactProgram that is not in the
  game's own list (the `ImpactRegistryResource` c4933fae-…), and retries programs that wait for natives whenever a
  native is registered or declared. `Abilities.Programs.Register(byte[])` does the same for raw blobs (it returns
  `waiting` while natives or the registry are missing); it needs the server world's thread, so a game client's menu
  `OnLoad` gets `InvalidOperationException` (register from `ServerStartingEvent` there:
  [lifecycle.md](../modding/lifecycle.md#which-thread-runs-onload)); `Programs.Count/Info/Variables/IdOf/Refresh`. Lab:
  `kiln.abilities selftest: 572/572 programs in the registry pass the verifier (max stack depth 25; …)` (server 27235125;
  create `kiln/data/kiln.abilities/selftest` to run it). Since 0.2.0-dev.32.37 it runs once Kiln's programs are in and
  counts Kiln's own copies among them; each program routed later is verified as it goes in (next section).
- **Room for programs** (since 0.2.0-dev.33.40, capability `abilities.program_room`). The game's own list holds 2,047
  programs, of which it uses 572 on Patch #2: about 1,475 for all mods together. When mods need more, Kiln makes the list
  longer, at the start of a step of the server's world, before any program runs. A mod has nothing to do for it.
  `Abilities.Programs.Register(byte[], out bool waiting)` may return `waiting = true` until the next step when the
  list needs to grow. The overload without the flag returns the id even when the program waits. `Abilities.Programs.Refresh()`
  counts only programs added from assets during that call. A later step can add more. Tried with 16,400 mod programs on
  a dedicated server. Growth in a hosted client has not yet been seen in a real game. On an unverified game build or
  with `"expandedRoom": false` in `kiln/config/content.json`, the list keeps its original size. A program without a place
  is then left out for that world, and the spell or buff that names it does nothing. One line in `kiln.log` gives the
  number of places used, which mods occupy most of them and whose programs were left out. Kiln repeats the line only
  when the numbers change. It retries assets and queued programs in the next world. If registration threw an exception,
  register again in that world.

### Kiln's natives and the game's native registry (since 0.2.0-dev.32.37)
The game's native registry takes **128 keys and cannot grow**: the ImpactSystem builds its map for 128 entries with no
allocator to grow it, and RegisterNative refuses the 129th key (docs/re/impact.md §11). 107 keys are the game's own
natives. Until 0.2.0-dev.32.37 every Kiln native took a key, so Kiln and every mod together had 21; a mod with 20 natives
left one for everybody else.

Now **no Kiln native takes a key**:
- Kiln registers one **router** per argument count that programs use, `kiln.Route<argc>` (`kiln.Route0` to
  `kiln.Route31`, listed in `Abilities.Natives.All` as `Builtin`). Only routers add keys. 21 are left after the game's
  107, so up to 21 different argument counts can be in use at once.
- When a program is registered (kiln.assets or `Programs.Register`), Kiln's copy of it is rewritten: each ECALL of a
  native that is not the game's (Kiln's `kiln.Log`, `kiln.Signal`, `kiln.AimPoint`, every mod's) becomes a call of
  the router for that native's argument count, at a **call site Kiln numbers** (a *route*: the native and the program's
  own site). The game hands a native the call's site, never its hash, so the site carries the route. The game's natives
  keep their calls and their keys.
- The router hands the call to the native, with the program's own site in it (`NativeCall.Site`, `NativeContext.Site`,
  `ImpactSignalEvent.Site`, managed calls' `Site`: unchanged), in the same step. Synchronous natives stay
  synchronous, managed natives suspend as before, attachments and wraps of the game's natives are untouched.
- Mods change nothing: a native keeps its declared name, and a program built for 0.2.0-dev.32.36 (bytes calling natives
  by hash) is rewritten when it is registered. The bytes as given are what "the same program again" compares.

What it answers:
| Case | Answer |
|---|---|
| a native taken off (its mod unloaded) | 0x1F, the instance stops with Error, as before; the route stays: the native registered again answers again |
| a native only declared (natives.json) and not registered yet | 0x1F until it registers; its routes take it then |
| a native registered again with another argument count | 0x2C for programs routed against the old count: Kiln's copy keeps the count it was checked against (the same bytes registered again change nothing; the program's new bytes go in in the next world, or under a GUID of their own); new programs get the new count |
| a program that calls `kiln.Route<n>` itself | refused at registration (`it calls kiln.Route1, Kiln's router`) |
| a program needing a router the registry has no room for | refused at registration, with the registry's count (22 argument counts in use) |
| a native registered before the first world whose name's FNV-1a-32 is one of the game's natives (a collision: a mod's names have a dot, the game's do not) | the world's setup refuses it (kiln.log; `StateOf` `Refused`; a sync native's mod gets `NativeRegistrationRefusedEvent`); the game's native keeps its key and its calls, and Kiln can wrap it (observe, attachments). Registered once the world is there, it is refused at once (`RefusedVanilla`) |

The routers' own 0x1F (a native only declared) and 0x2C say in kiln.log which program, native and site (the first five):
`kiln.abilities: program 0x… calls native pool1.Fn7 (0x…) at its site 0x… with 1 argument(s), but the native is
registered with 3 now: answered 0x2C, …`. `NativeCall.Site`, events and these lines always name the program's own site
and the native, never the router or the numbered site.

**What a routed call costs**: 4.3 ns more than a native's own thunk did, 6.0 ns with 4 threads calling at once
(`route_bench` in `native/services/abilities/tests/run.sh`: the production thunk and dispatch built with -O2, the same
sync native through its own thunk and through `kiln.Route2`). The router reads the route (no lock), the native's slot and
argument count, and counts the call on its thread's own counter.

Limits that remain: 3936 Kiln natives in all (slots, every mod together; no limit per mod), 1,048,576 routes (distinct
native and call site; the same call site in another program shares one), 21 router keys (argument counts in use).
Names: no mod registers or declares a `kiln.*` name, nor one whose FNV-1a-32 is a Kiln native's or a router's
(`spoof.dFmadsX` collides with `kiln.Route1`: refused).

**The numbers**: `Abilities.Natives.Usage` (any thread; `NativeUsage`: `KilnNatives` / `KilnNativeLimit`, `PerMod` by mod
id, `Routers`, `Routes`, `RegistryKeys` / `RegistryKeyLimit` / `GameKeys` / `RegistryKeysFree`, `RoutedCalls`,
`RouteMisses`, `RouteArgcRefused`; null before 0.2.0-dev.32.37), the native counters' new fields
(`KilnNativeCounters.registry_keys` .. `route_argc_refused`), and one kiln.log line per world when its programs are in:
`kiln.abilities: natives (the world's programs are in): 53 Kiln native(s) [native-pool-helper 50, kiln 3] of 3936 slots,
no limit per mod: they take no key of the game's registry; 0 router(s) carry their calls (argument counts none yet)
through 0 route(s); the game's native registry holds 107 of the 128 keys it takes (107 the game's own)` (lab, server
27235125: the 50 natives of `mods/tests/native-pool-helper` and Kiln's own, before any program called one; the routers
come with the first program that calls them). Each
program's line says how many of its calls were routed (`... max stack depth 6, 102 call(s) of Kiln natives routed`), and
each router once when it goes into a registry.

Code: `native/services/abilities/natives_core.h` (router_hash, RouteTable, ecall_pcs), `abilities.cpp` (router_slot,
ensure_routers, route_program, dispatch_routed, refuse_vanilla_shadows; the thunk puts the numbered site back after the
call). Tests: `native/services/abilities/tests/registration_test.cpp` (174 natives of 6 mods and Kiln through 7 router
keys, unload and load again, another argc, declared before registered, a full registry, a game native's hash found at
the setup, the routers' kiln.log lines, routers called on four threads while the tick thread registers, routes, unloads
and registers one native again and again with another argc: also under TSan; built once more as `route_bench`),
`route_tsan_test.cpp`, `natives_test.cpp`, `programs_test.cpp` (a routed program across worlds, the verifier on Kiln's
routed copy, no router for a program that waits), `managed/tests/Kiln.Blocks.Tests/NativeRoutingTests.cs`,
`NativesStateTests.cs`. With `kiln/data/kiln.abilities/selftest` (labs) the selftest runs once Kiln's programs are in
and counts Kiln's own copies among them; each program routed later says `kiln.abilities selftest: program …'s routed copy
passes the verifier (max stack depth N, N as given)`. Review lab (server 27235125, abilities-test natives-only with
natives-helper and the selftest, built at b3943b80): 23 PASS, 0 FAIL, among them `PASS no key per native: 300 of 300
more sync natives Ok (last: True ""); the game's registry 110 keys before, 110 after (of 128); 312 Kiln natives` (the
game's 107 and the routers of 1, 2 and 6 arguments), and 11 `routed copy passes the verifier` lines, each at the depth
the program had as given. Lab
(server 27235125, player-free; `mods/tests/native-pool-test` with `native-pool-helper`, 50 `[ImpactNative]` natives of 1 to 6
arguments): 16 PASS, 0 FAIL, among them `PASS the game's native registry holds 107 of the 128 keys it takes: the game's 107
and 0 router(s), nothing per native (21 left)`, `program 6e617469-… registered …: 965 code words, max stack depth 6, 103
call(s) of Kiln natives routed`, `PASS loaded: one program calls all 50 natives through the routers: 50 right answers
between Kiln's kiln.Signal at both ends (52 signals)`, `PASS … every answer in the program's start step`, `PASS …
kiln.Signal sees the program's own call sites, not the routed ones`, `PASS after native-pool-helper's unload … its 50
natives are taken off (50 Dead)`, `PASS unloaded: the program's opening kiln.Signal arrives and it stops at the first
removed native`, `PASS loaded again: … 50 right answers …`, `PASS loaded again: the routes stay as they were (103)`; at the
end 6 routers (`kiln.Route1` to `kiln.Route6`) and the registry at 113 of 128 keys.

### kiln.AimPoint (since 0.2.0-dev.32.37)
`kiln.AimPoint` gives a program the point a player aims at: the answer of
[`Players.AimPoint`](player-state.md#aim-point-since-020-dev3237), which a program could not ask itself (no voxel ray
inside a world program). It is Kiln's own synchronous native, registered by the core's owner (only that owner takes
`kiln.*` names), with a typed declaration:

| Arg | Type | Dir | Meaning |
|---|---|---|---|
| `args[0]` entity | `ecs.EntityId` | in | whose aim: a player (in Kiln's blocks, the caster, `getRoot`) |
| `args[1]` range | `float32` | in, optional | metres the view reaches, rounded up to half a metre, 0.5 to 200 (not connected: 50) |
| `args[2]` point | `WorldTransform` | out | the point, turned to face away from the player (yaw only), scale 1 |
| `args[3]` position | `float3` | out, optional | the same point's position |

- **The answer.** It pushes 1 when it wrote the point: a creature or other player the view met first (where the ray met
  its body, or where it stands while a ground-aimed spell is in hand; since the aim-entities fix of 0.2.0-dev.32.37), the
  ground ring of a ground-aimed spell (unless it lies behind such a creature), a surface the view met, or the ground below
  the ray's end. It
  pushes 0 and writes nothing when there is no answer: the entity is no player, nothing is on the ground within reach,
  or the point is not known yet.
- **Fill first.** Put a fallback place in the out variables before the call. It stays when the answer is 0.
  Ordinary effects use the place where the effect happens. For a stationary zone that needs a floor and must skip
  placement on failure, use [ground placement for zones](../modding/blocks.md#ground-placement-for-zones).
  This option leaves `kiln.AimPoint` and its combat targeting unchanged.
- **The cache.** The rays are cast in Pre, on the tick thread, and kept per player. The native reads that answer
  inside the call (job thread, no ray). A compiled spell requests aims for players who have that spell selected
  or in hand. A selected spell can therefore have an aim before the player draws the staff. Only a spell in use
  supplies its ground ring. When equipment cannot be read, Kiln considers all players for those spell ranges.
  A non-spell block that places at the aim or a call to `kiln.AimPoint` also requests aims for all players.
  A stationary zone using `kiln.ZoneGround` alone keeps the spell restriction.
  - Players whose aim a program requested in the last 2 s take turns first. Up to two of them get a turn each step,
    or one when other eligible players are waiting.
  - Other eligible players get up to two turns per step in total. One turn advances the rotation. A second turn can
    prepare a newly selected or drawn spell. Simultaneous changes can still take several steps to reach everyone.
  - An answer expires after 1 s. A move of more than 8 m, a change of player or a new world invalidates the old aim.
  - Each player gets up to six ranges. Exact floors for selected and held spells come first, followed by the
    player's recent requests, other ranges of those spells and the shared requests. Kiln keeps the last twelve
    shared ranges. One view ray covers the longest range, with a ground ray below each endpoint the view passes.
  - The cache casts at most 16 rays per step out of the shared 64. Creatures that stop a view cost no ray
    ([Players.AimPoint](player-state.md#aim-point-since-020-dev3237)). The cache asks the world which creatures there are
    five times a second and reads where those near a view stand in every step it casts, so a creature that just
    appeared can take up to 0.2 s to stop a view; one that moved is met where it stands.
- **The first call.** A call for a range nobody asked for before answers 0 until the next step casts it.
- **The point is the client's camera** ([Trust](player-state.md#aim-point-since-020-dev3237)): a modified client can aim
  through a wall. A program that must not reach past one checks the way itself; Kiln's block teleports do (`sight`),
  and so does a dig with `sight` ([blocks.md](../modding/blocks.md)).
- **Only Kiln's.** No mod registers, declares or takes off a `kiln.*` native, nor a name whose FNV-1a-32 equals
  `kiln.AimPoint`'s (such a collision is easy to make): `Natives.Register`, `RegisterSync`, `Declare` and `DeclareTyped`
  throw `ArgumentException`, and the core refuses it too (lint KL514 for an `impact/natives.json` entry).
- **Lab** (`mods/tests/aim-effects-test`, server 27235125): `Kiln's native kiln.AimPoint (0x2c49225a, argc 4)
  registered`, `Live`. A zone at the aim stood at the bot's aim point, exactly. An effect at the aim with a teleport
  to its place moved the bot 14.9 m, to 0.17 m from the aim.
- Its slot is one of the game's free native keys, taken once per process (`kiln.log`: `Kiln's native kiln.AimPoint
  (0x2c49225a, argc 4) registered`). With an older kiln-abilities.dll it is not registered, and a program that calls
  it stops with Error 0x1F.
```
        ; the caster's aim within 30 m, else where the program stands
        ecall getTransform($point, $pos, $self)
        pop
        ecall kiln.AimPoint($caster, $range30, $point, $pos)
        pop
```

### kiln.Summon (since 0.2.0-dev.32.37)
`kiln.Summon(op, caster, summon, rule)` is the native a `SummonBlock`'s program calls ([Summons](#summons-since-020-dev3237)).
Kiln's own synchronous native like `kiln.AimPoint`, typed, registered once a block with a tracked summon is compiled:

| Arg | Type | Dir | Meaning |
|---|---|---|---|
| `args[0]` op | `uint32` | in | 0: room, 1: track |
| `args[1]` caster | `ecs.EntityId` | in | the program's root (`getRoot`) |
| `args[2]` summon | `ecs.EntityId` | in, optional | op 1: the spawned summon (none: the spawn failed) |
| `args[3]` rule | `uint32` | in | FNV-1a-32 of the block's group, which the compile registered |

- **op 0** pushes 1 when the caster may have the rule's `Count` more, else 0 (the program then skips its spawns). Only a
  refusing cap asks; it reserves the room for that program instance until it hands its summons over (2 s at most), so
  two casts in one step cannot both take the last place.
- **op 1** pushes 1 and queues the summon; the tick thread tracks it between steps and makes the room for a cap that
  replaces. The call only reads Kiln's table and queues (job thread): no world access inside the step.

### kiln.ZoneLine (since 0.2.0-dev.33.23)
`kiln.ZoneLine(op, n, place, v, seconds)` is the native a `ZoneBlock`'s program calls for `Facing = ZoneFacing.Level` and
for a line that follows the ground (`FollowsGround`; [Walls](../modding/blocks.md#walls-across-level-and-on-the-ground)).
It is Kiln's own synchronous native like `kiln.AimPoint` (`0xa7da3907`, argc 5), typed, registered on the server's first
step after a block that needs it is compiled. No mod registers, declares or takes a name whose FNV-1a-32 equals it
(`spoof.iipg4L` does: refused; lint KL514). Where it is not registered (`abilities.natives.sync` unavailable on that game
build, or an older kiln-abilities.dll), a program that calls it stops with Error 0x1F, as one that calls `kiln.AimPoint`:
a zone with `Facing = ZoneFacing.Level` or `FollowsGround` then does not start. The capability row
`abilities.natives.sync` says why, or for an older kiln-abilities.dll the `kiln.log` line `kiln.abilities: Kiln's native
kiln.ZoneLine was not registered: ...`.

| Arg | Type | Dir | Meaning |
|---|---|---|---|
| `args[0]` op | `uint32` | in | 0 level, 1 ground, 2 ready, 3 copy, 4 hit, 5 end |
| `args[1]` n | `uint32` | in, optional | op 1: the line's stretches, 1 to 16 (+`0x100`: across its heading, centred on `place`); op 3: a stretch's index |
| `args[2]` place | `WorldTransform` | in/out, optional | op 0: turned to its heading alone, where it is (position and scale stay); op 1: where the line is put |
| `args[3]` v | `float3` | in/out, optional | op 1: (length, half its width, how far above or below the ground is looked for: above 0, tested 0.5 to 32); op 3: out, the world offset from the line's height to the ground under stretch n; op 4: in, where one stands |
| `args[4]` seconds | `float32` | in, optional | op 1: the zone's seconds |

- **op 0 level** pushes 1 and turns `place` to the yaw of where it faces (looking straight down, where its top points;
  straight up, where its bottom does; no rotation or not a number: none). Any thread, no table.
- **op 1 ground** pushes 1 and keeps a line for this program instance (its impact id and self), its stretches waiting for
  their ground; 0 (refused) on a game client, for numbers out of range, or with 256 lines kept already. A second ask of the
  same instance replaces its line.
- **op 2 ready** pushes 1 once every stretch has its ground or stopped looking (1 s after the ask), and for a line it does
  not know.
- **op 3 copy** pushes 1 and writes the offset (0, ground − line's height, 0); 0 and nothing for a line it does not know.
- **op 4 hit** pushes 1 when the point is within half the width of the line laid stretch by stretch at each stretch's
  height (the stretch under it and both beside it, so a step between two is not a gap); 0 for a line it does not know.
- **op 5 end** pushes 1 and forgets the line. A line also goes 10 s after its zone's seconds, and every line at the
  world's end.
- **The rays.** The calls only read and write Kiln's table (job thread). The abilities service's tick (the server's tick
  thread, between steps) casts `Queries.GroundBelow` for the waiting stretches, oldest line first, at most 16 rays a step
  for every line together, out of the step's shared 64 ([queries.md](queries.md#the-budget)): from 0.25 m above the line
  down the reach and 0.25 m. Where that starts inside the ground (the game's ray answers a start in an occupied cell as a
  hit at distance 0), the stretch climbs: the next ray starts 1 m higher (reach / 8 for a reach over 8.25 m, so at most 8
  climbing rays) and looks down to where the last one started, until one starts in the air or one has started at the
  reach. The surface that ray finds is the top of the ground the line runs into, not a roof, a ceiling or an overhang
  above it. `NotLoaded` is asked again next step, `BudgetExceeded` waits for the next step, other refusals leave the
  stretch at the line's height.

### kiln.HasMovement (since 1.0)
`kiln.HasMovement(entity)` (argc 1) is Kiln's synchronous native used by `OnHit`/`OnKill`/`OnHitTaken` blocks with
`TriggerTargets.Creatures` or `TriggerTargets.Objects` ([Choosing what hit and kill triggers count](../modding/blocks.md#choosing-what-hit-and-kill-triggers-count-since-10)).
It pushes `1` when the entity is a player or carries the game's `Movement` component (checked concurrently via
`WorldConcurrent` with no tick-thread hop) and `0` otherwise (chests, props, furniture, traps, training dummies). If
`world.concurrent` is off at runtime on a degraded build, registration logs a warning and non-player entities evaluate
as `0`.

### kiln.AreaProps and kiln.AreaPropNext (since 1.0)
`kiln.AreaProps(caster, place, damage, attackMod, specId)` (argc 5) and `kiln.AreaPropNext(batchId, outTarget,
outDamage, outAttackMod, outScaleAttr, outAttackCategory, outPushBack, outHitReaction)` (argc 8) are Kiln's
synchronous natives used by `Kiln.Blocks` area effects and deliveries with `HitProps` ([Area effects hitting props](../modding/blocks.md#area-effects-hitting-props-since-10)).
`kiln.AreaProps` runs on the Impact job thread and enqueues the area burst (caster, transform, live 52-byte `DamageSetup`,
`attackMod` and shape spec) without touching tick-thread state. On the next server `Pre`, `Kiln.Blocks` queries
overlapping colliders through `Queries.CollidersInBox` (`queries.collider_volume`), filters to unprotected breakable
props inside the exact shape (excluding containers with `InventorySetup`/`Inventory`, `DisableDestructible`, Kiln
`GameplayActions.Break` zones/objects, and active vanilla bases for non-player casters), enforces at most one hit per
prop per step and a 64-hit/step work cap (deferring excess hits to the next step), and starts Kiln's prop-hit program
with `Root = caster`. That program validates caster and each target with `isValidEntity`, loops over
`kiln.AreaPropNext`, and calls vanilla `applyDamage`, preserving Flame Altar base permissions and destructible material
rules.

## Impact program and native contract (runtime side)

`docs/kiln/modding/impact.md`
states the same contract from the tools side (lint codes E_*; the test vectors in `tools/impact/tests/vectors/` give the
runtime verdict of each rule, and the C++ verifier matches all of them).

1. **Packaging.** A program is a plain `keen::ImpactProgram` blob (type hash `0xd4922d88`), exactly the bytes the game
   keeps for a resource: GUID = `programGuid` (+0x04), id (+0x00) = FNV-1a-32 of the 16 GUID bytes (game byte order).
   Mods ship it through kiln.assets: `impact/*.kimp` + `impact/cook.json` are cooked to
   `assets/cooked/impact/<stem>.bin`, listed in `assets/assets.json` as
   `{"kind":"resource","type":"keen::ImpactProgram","part":0,"mode":"new","guid":"…","file":"cooked/impact/<stem>.bin"}`.
   At every server world start kiln.abilities lists the `keen::ImpactProgram` resources kiln.assets serves, verifies
   each GUID the game's ImpactRegistry does not hold yet, and inserts it. `Abilities.Programs.Register(byte[])` is the
   managed path for raw blobs (same verifier). Vanilla GUIDs are never replaced at run time (running instances read
   their program's code live); a boot-time override is kiln.assets' business. Kiln keeps every program it inserted
   (kiln.assets' and registered ones) across worlds of a game session and puts them back into each new world's
   registry once the game has loaded it, asking the registry itself, as a new world's registry can sit at the old one's
   address (#108). Registering the same bytes again succeeds (in a new world it puts the program back), so a mod may
   register at every world start; other bytes under a GUID are refused while a world's registry holds it.
2. **Kiln natives.** Name = `"<modid>.<Name>"` (`modid` as in kiln.mod.json, `Name` = `[A-Za-z0-9_]+`); the ECALL hash
   is FNV-1a-32 over the full UTF-8 name. The engine's registry keeps a 32-byte display name (registerNative traps on
   longer names), so longer names are registered with a truncated display copy; the hash is always over the full name.
   Natives are declared in the mod's `impact/natives.json`
   (`{"format":1,"natives":[{"name","hash","argc","returns","suspends","args":[{"name","type","dir"}],"doc"}]}`,
   args in `args[]` index order). A name whose hash collides with one of the 107 vanilla natives or with another live
   Kiln native is refused (registerNative would overwrite the vanilla native). Built-ins (mod id `kiln`, never
   suspend):
   - `kiln.Log` (`0xc0b137a7`), argc 1: `args[0]` in: any variable handle (logged typed) or a raw integer. Writes one kiln.log line
     (program, impact id, self entity, site). Pushes 1.
   - `kiln.Signal` (`0x38b05baf`), argc 2: `args[0]` in "value": any variable handle (type + up to 64 bytes) or a raw u32;
     `args[1]` in "tag": a raw u32 or a handle to a uint32/sint32 variable. Posts `ImpactSignalEvent` to managed mods
     in the next Pre and pushes 1 at once.
   - `kiln.AimPoint` (`0x2c49225a`, since 0.2.0-dev.32.37), argc 4, synchronous: the point a player aims at. See
     [kiln.AimPoint](#kilnaimpoint-since-020-dev3237) below.

   Managed natives registered with `Natives.Register` run on the tick thread: their ECALL suspends (result byte 1) and
   re-runs the next step, which then pushes the handler's value (`"suspends": true` in natives.json; the result is only
   valid after the resume). `Natives.RegisterSync` and `[ImpactNative]` natives answer inside the call (`"sync": true`).

   **Typed declarations** (since 0.2.0-dev.29). kiln.abilities reads every loading mod's `impact/natives.json` when it
   starts (the profile's enabled Kiln mods and the drop-ins of kiln/mods without `.disabled`; kiln.log: `impact/
   natives.json of N mod(s): T typed and A argc-only declaration(s)`), before any program is verified. An entry with
   `"sync": true` is a typed declaration: each argument's `"type"` (one impact type name, or `"any"`) and `"size"`
   (bytes; omitted = the type's known size) bind, with `"optional"` (may be 0, not connected) and `"raw"` (takes a raw
   integer). Any other entry declares the argc only, as before (its argument types stay notes for the cook). The same
   from C#: `Abilities.Natives.DeclareTyped(fullName, params NativeArg[])`; natively `native_declare_typed`. With a typed
   declaration:
   - the verifier refuses a program whose ECALL pushes (ICONST/ICONST0/ICONST1 right before it) a variable of another
     type or size, a raw value for a variable argument, or nothing for a required one: `E_ARGTYPE: code pc 4: native
     0x0d6eb872 args[1] is variable 2 (type 0xe89f7410, 4 bytes); it takes type 0x9859f31e (4 bytes)`. A call of a
     native declared by argc only and not registered yet passes with a `W_ARGTYPE` warning in kiln.log;
   - every call (sync or managed) is checked before its handler runs: another type or size, a raw value, a handle
     out of the layout or the data: 0x2C; a required argument not connected: 0x18 (the instance stops with Error; the
     handler is not called). This also covers programs registered before the declaration.
   - the cook (`tools/impact`) reports the same type mismatch as an error (`E_ARGTYPE`) instead of `W_ARGTYPE`.
   Lab: `PASS a program passing float32 to an int parameter is refused at registration (E_ARGTYPE)`, `PASS an
   argc-only declaration still warns`, `PASS ... and answers 0x2C at run time once the native is typed: 1 call refused
   0x2C (float32 for int), 1 refused 0x18 (not connected), 0 handler call(s)`, `PASS types
   sint32/float32/bool/Time/EntityId/WorldTransform round trip`.
3. **Arguments.** ECALL pops `argc` (≤ 31) values; `args[0]` = the top of the stack (the last value pushed), which is
   the game's own convention (applyDamage `args[0]` = wasBlocked output, `args[1]` = root attacker, `args[2]` =
   target). A value is a variable handle `0xFFFF0000 | index` (resolved through the native context's
   `dataLayout[index].offsetInBytes`), 0 ("not connected") or a raw u32. In the assembler, `ecall Name(a, b, c)` means
   `args[0] = a`. Kiln natives also get the call-site id (native context +0x58, the editor node id; unique per site).
   Result byte: 0 = ok (the value byte is pushed), 1–3 = suspend (the same ECALL runs again next tick), ≥ 4 = error.
4. **Verification before a program is inserted** (lint itself is offline in `tools/impact`):
   - blob arrays and strings inside the blob; id == FNV-1a(GUID);
   - opcodes 1..30 only, operand words inside the array (BR/BRT/BRF/ICONST/LOAD/GLOAD/STORE/GSTORE 1, COPY/CALL/ECALL
     2, the rest 0); jump targets on instruction starts in the same array; code and codeShutdown both end in HALT and
     never fall off the end;
   - stack depth, from pc 0 at depth 0 in both arrays, over the control-flow graph: IADD..ILEQ pop 2 push 1; BR 0/0;
     BRT/BRF pop 1; ICONST/ICONST0/ICONST1/DUP/LTIME/GLOAD push 1 (DUP needs depth ≥ 1); INC/DEC/TIMEFF 1/1; COPY 0/0;
     ECALL pops argc and pushes 1; GSTORE/POP pop 1; RVM/DSELF/HALT 0/0. The depth at a pc must be the same on every
     path, never below 0, and **never above 31**: the instance stack is 32 u32 slots (createImpactInstance allocates
     0x80 bytes) and slot 31 holds the canary `0xBAADF00D`, which the interpreter checks after every run (fatal when
     overwritten). The header's `stackSize` is not trusted;
   - GLOAD/GSTORE operand = `0xFFFF0000 | index`, index < dataLayout count, variable type one of uint32 `0x32940bec`,
     sint32 `0x9859f31e`, float32 `0xe89f7410`, bool `0xc894953d`, Time `0xdfe4e404`; COPY operands are variable name
     hashes of two present variables of the same type; variable `offsetInBytes + size` inside `data`;
   - every ECALL hash is a vanilla native, a live Kiln native or one declared in a loaded mod's `impact/natives.json`,
     with the matching argc (the blob carries no argc); a typed declaration's argument types and sizes (above);
   - every ECALL site that calls a query native (forEachEntityWithFactionInRange `0x19143416`, destroyFactionQuery
     `0x93e40aa9`, forEachPlayerInRange `0xa8787e70`, destroyPlayerQuery `0x22a62ea4`, entityInRangeWithFaction
     `0x61946152`) is listed in `queryCallIds` (createImpactInstance preallocates query state only for those sites);
   - code and codeShutdown hold at most 65535 words each (pc, sp and branch targets are u16);
   - CALL, RET, LOAD and STORE are refused until their frame semantics are proven at run time (0 uses in the 571
     vanilla programs).

## Events (Kiln's bus, tick thread, Pre)

| Event | When | Writable / cancel |
|---|---|---|
| `ImpactStartingEvent` | a new instance (held one step, see holds) before its first run | variables (`Set`, `Scale`, `Instance`); `Cancel()` destroys its entity |
| `ImpactStartedEvent` | the Pre after an instance was created (configs applied) | observe |
| `ImpactEndedEvent` | an instance reported by Started/Starting no longer exists | observe |
| `ImpactNativeEvent` (`ImpactDamageEvent`, `ImpactBuffEvent`, `ImpactSpawnEvent`) | the Pre after a wrapped vanilla native ran (copy of its args) | observe (rewrite: `Natives.Wrap` / `OnDamage`, job thread) |
| `ImpactSignalEvent` | the Pre after `kiln.Signal` ran | observe |
| `SequenceStartedEvent` / `SequenceEndedEvent` | an actor's `Actor.sequenceRuntimeId` changed | observe |
| `BuffGainedEvent` / `BuffEndedEvent` (since 0.2.0-dev.32.37) | a watched entity's buff slots changed since the previous step (players in game, `WatchBuffs`, immune targets) | observe (keep a buff off: `GrantImmunity`) |
| `BuffRemovedEvent` | Kiln's `RemoveBuff` took a buff off (the game's answer) | observe |
| `AbilityCastEvent` | a scripted ability passed its checks, before anything is paid | `Cost`, `Reason`, `Cancel()` |
| `AbilityCastedEvent` | the cost was paid, the cooldown started, OnCast is starting | observe |
| `ImpactOrphanedEvent` (since 0.2.0-dev.32.37) | a tracked instance was seen orphaned, once ([Impact instances](#impact-instances-since-020-dev3237-kiln116)) | observe; `Instance.Release()` |
| `ImpactReleasedEvent` (since 0.2.0-dev.32.37) | Kiln put an instance on the game's end list for a mod (a track's rule or `Release`) | observe |
| `ImpactPoolPressureEvent` (since 0.2.0-dev.32.37) | the pool reached a mod's `WatchPressure` threshold | observe |

Events are built only while someone subscribes (the native side collects nothing without interest).

## Native (other services)
`api->service("kiln.abilities", 1)` in `on_ready`. Table: `status`, `set_listener` (one listener: the managed
Kiln.Abilities; it gets every event of the previous step in Pre as an array of 640-byte `KilnAbilityEvent` and returns
its interest mask, `KILN_ABILITY_INTEREST_HOLD` for holds), `hold_filter`, `instance_vars/read/write/info`,
`entity_overrides` (config overrides for the next instance on an entity: by config id, name hash or index),
`program_count/info/vars/register/refresh`, `native_count/at/find/declare/register/unregister/complete/wrap/observe`,
`set_wrap_dispatcher`, `call_original`, `release_owner`, `attr_get/attr_add`, `sequence_state`, `sequence_play`;
appended in 0.2.0-dev.29 (check `header.size`): `native_register_sync` (a native answered inside the call by its own
`fn`, refusals as `KILN_NATIVE_REFUSED_*`), `native_counters` (`KilnNativeCounters`: calls in flight, sync calls,
faults, calls over budget, calls of a removed native, attachment callbacks entered and filters that skipped a call,
calls a typed declaration refused, retirements finished late, watchdog reports, attachments by state), `native_attach` / `native_detach`
(one callback per attachment, `KilnNativeFilter`, stages `KILN_NATIVE_BEFORE / INSTEAD / AFTER`),
`native_declare_typed` (`KilnNativeArg`), `native_state` (`KILN_NATIVE_STATE_*`), `native_attach_state`
(`KILN_NATIVE_ATTACH_*`), `native_ecs_read` / `native_ecs_write` (the ECS bridge inside a call; state in
`KilnNativeCounters.ecs_state`, `KILN_NATIVE_ECS_*`); appended in 0.2.0-dev.30.3 (check `header.size` >= 320):
`item_use` (an item used from a player's slot, [Using an item](#using-an-item-since-020-dev303-mod-api-0213)); appended in
0.2.0-dev.32.37 (check `header.size` >= 384): `impact_pool`, `impact_list`, `impact_get`, `impact_release`,
`impact_track`, `impact_untrack`, `impact_notes` ([Impact instances](#impact-instances-since-020-dev3237-kiln116)). `release_owner` must be called on the tick thread (else `KILN_ERR_WRONG_THREAD`): it closes
the owner's natives and attachments to new calls first, waits at most 2 ms for calls inside, and finishes the rest in
a later Pre (`owner N retired K step(s) late: its last native call left`). At the server world's stop it waits up to
the same bound for calls inside (`the server world stops with no Kiln native call inside`).

How it hooks (all fail soft; `kiln.abilities: natives on, programs on, instances on, attributes on, sequences on`):
- `registerNative` (0x996b80) is detoured at boot to capture the game's 107 natives per registry; at the server
  world's first Pre Kiln re-registers applyDamage/applyBuff/spawnEntity (and any wrapped/observed hash) with its own
  thunks that call the game's function, and registers kiln.Log, kiln.Signal and managed natives in free slots
  (registry capacity 256). Thunks run under SEH: a fault in Kiln's part runs the game's native; a fault inside the
  game's native stops that instance (error 0x1f) instead of the process.
- `createImpactInstance` (0x993eb0): new instances (events, holds, moving entity overrides to the instance).
- `runImpact` (0x99c1e0): first-run overrides, holds, the native registry pointer (EcsIterCtx+0x110).
- The ImpactRegistry map (`*(ImpactSystem+8)`, identity hash, linear probing) for program lookups and inserts; the
  instance pool lookup (0x9932f0); `TriggerSequence` (0x369d0); kiln.combat's AttrFind/AttrAdd.

## Impact memory watch
Since 0.2.0-dev.29.19 (inbox 116: a 2 h session ended in slow motion, teleporting and a crash after the game's impact
memory filled up). A server world's `impact::ImpactSystem` takes every impact's stack, hit memory and collision arrays
from one 16 MiB pool (the game's server-world setup makes it; a client world has no pool: impacts run on the server
world only, a dedicated server's or the hosting PC's). When it is full, every new hit or attack fails (the game logs
"[impact] Impact System could not allocate impact (collisions)" once per lost hit), the world crawls and the game can
crash. kiln.abilities watches the pool read-only (it changes nothing in the game); its lines name the world (the server
world; the client world's watch finds no pool and stays silent). Layout and evidence: [docs/re/impact.md](../../re/impact.md)
section 10 and dev32/out/rea-impacts/REPORT.md section 4.

What `kiln.log` says:
- Once per world session: `kiln.abilities: impact pool watch on for the server world: 16 MiB, 0.4% used (peak 0.4%),
  3 live impact instances (peak 9); kiln.log warns at 50/75/90%`. A layout check that fails says so in one line and the
  watch stays off for that world; a read that faults switches it off for the process in one line.
- A warning the first time the pool reaches **50 %**, **75 %** and **90 %** in a session: `WARNING: the server world's
  impact memory is 75% full (...; 900 live impact instances, peak 901) ...`, followed by the **top 5 programs** by live
  instances: `top programs by live instances: 734 x 0c3a7176-9336-47a3-ae98-d9433ac5ffbb (the game's generic melee
  hit: weapons, tools, most enemies); ...`. A program that is not in the game's own list is marked "a mod's program".
- At the first 75 % (or 90 %) warning of a session, once: **the 20 oldest live instances of the top program**, one line
  each: the impact id, its age (Kiln notes when each instance was created), the hit entity (on the server world: whether
  it still exists and its template), its `LifeTime` (length, time left, and the enforce/prevent/triggered destroy flags)
  and the attacker/owner (the impact's hierarchy root) with its template. A hit should live about 0.15 s; instances
  hundreds of seconds old with a LifeTime long past its end are the leak.
- `the server world's impact memory is back under 40%` (info) when it falls under 40 % after a 75 % warning.

`kiln/logs/tick-stats.jsonl`: the server world's minute line ends with
`"impact":{"used_pct":6.69,"peak_pct":9.37,"capacity_mib":16,"live":23,"live_peak":140}` (bytes in use and their peak
as % of the pool, its size, live impact instances and their peak), absent when the pool could not be read.

`<game>/kiln/control/impacts` (a text file): `dump` logs the top programs and the oldest instances once, while the
game runs (Kiln deletes the file after reading it; checked every 2 s); `off` switches the watch off (no warnings, no
creation times, no `impact` in tick-stats) until the file is removed or says something else.

Costs: createImpactInstance's detour adds one clock read and one lock-free table write (a fixed 256 KiB table, keyed by
the instance's slot so it never grows); each world reads five numbers every 0.5 s; the instance walk runs only at a
warning or a dump.

### Makers and orphaned instances (since 0.2.0-dev.31.33, kiln#116)
How the game ends an instance (evidence: [docs/re/impact.md](../../re/impact.md) section 10, "How an instance ends"):
only through its entity's `Impact` component, when that entity is destroyed or its program runs DSELF. An instance no
live `Impact` names any more is **orphaned**: the game never ends it, and it holds impact memory until the world ends.
Fuzen777's report on kiln#116 showed 875 such melee hits (`0c3a7176-…`) whose hit entities were long gone.

- **Makers.** On the server world (dedicated or hosted) each new instance is looked at in the next step: the hit
  entity's template, its hierarchy root and that one's template, its position, and how long after the world's load and
  after the last teleport (kiln.gameplay) it was made. At most 32 a step; beyond that an even sample (the rest are
  counted as not sampled). The detour itself only adds a wait-free ring write (no lock, no allocation).
- **Orphan counts.** Once a minute the server world's pool is walked (at most 8,192 instances, one component read each). While
  there are orphans, `kiln.log` says (a warning):
  `impact pool (server world): 875 of 1458 live impact instances are orphaned (+96 in the last minute): the game never
  ends these (860 with their impact entity gone, 15 whose impact entity runs another instance; 3 more are on the game's
  end list); by program and maker (the maker is known for 812 of them, 612 made within a minute of the world's load or a
  teleport): 843 x 0c3a7176-… made by <hit template> (root <root template>), …`, then what the first look at the
  minute's new instances found (how many had their entity already gone, or an entity that already ran another one, and
  how many owned ones had no `ImpactInitialized` yet) and what a second look one step later found: instances whose
  entity now runs another instance, with the programs and makers of those. That is an observation, not proof of
  reinitialization or of which code changed the entity. Static checks show that the game's impact setup makes no second
  instance while the first lives and is `Initialized`; a full command buffer only delays the tag until a later add
  succeeds ([impact RE](../../re/impact.md), section 10). The melee leak's cause is still unproven. The remaining
  candidate explanations are inferred: a mode-4 destroy (verified to skip the Impact destroy callback; its game caller
  looks like a rollback), or code outside the game interfering with the impact id, removing `Impact` without its normal
  callback, or destroying in mode 4. Neither has been demonstrated as the cause in the reported session. One line when
  the orphans are gone again. The 50/75/90 % warnings and `dump` carry the same line, and each of the 20 oldest instances
  says what the game can still do with it and what made it.
- **Opt-in cleanup.** `kiln/kiln.json`: `"impacts": {"orphanCleanup": true, "orphanCleanupAfter": 60}` (off by default;
  10 to 3600 seconds). On the server world (a dedicated server or the host), every 10 s, an orphan whose impact entity
  has been gone for that long (no `Impact` component, and no entity of that id at all) is put on the game's own end
  list with `impact/ScheduleEnd`, the call the game's `Impact` destroy callback makes, and only when the instance is
  `Initialized`, as the callback asks first. The game ends it at its next
  step: its shutdown code runs, its memory and slot go back. At most 256 per count. Instances whose entity lives (one
  whose `Impact` runs another instance) are left alone: their shutdown code would run on that entity. The minute's line
  says how many it ended and of which programs. Restart the game or server after changing kiln.json. It stays the
  server admin's switch for every program (off by default); since 0.2.0-dev.32.37 a mod can do the same for the programs
  or templates it chooses, case by case: [Impact instances](#impact-instances-since-020-dev3237-kiln116).

### Stamina hits of Chain Lightning and Lightning Channel (since 0.2.0-dev.31.33, kiln#116)
The game's `1704a6f1-…` program (four templates: `Base_Player_ApplyStaminaDamage_IntScaling`,
`Player_Spell_ChainLightningT2_ApplyStaminaDamage`, `…T5_…`, `Player_Spell_LightningChannelT4_ApplyStaminaDamage`)
destroys its entity only when its hit empties the target's stamina; every other hit halts and stays for the session
(562 of them at Fuzen777's 50 % warning). kiln.content gives the four templates a 2 s `LifeTime` when the game's
resources come up (before the game reads them), so the game's own lifetime program removes each one after its hit and
the instance ends normally. The hit is done in the program's first run. On by default;
`"impacts": {"staminaLifeTime": false}` in `kiln/kiln.json` switches it off. kiln.log: `gamedata: impacts: 4 of 4
stamina-damage impact templates of Chain Lightning and Lightning Channel get a 2 s LifeTime …`.

## Impact instances (since 0.2.0-dev.32.37, kiln#116)
`Abilities.Impacts` lets a mod read the server world's impact instances, track the ones it cares about, hear when one is
orphaned and end it through the game's own end path. The owner's decision on kiln#116: Kiln gives the mechanism, and each
mod manages these objects itself, case by case. Kiln ends nothing here unless a mod asks: a track can carry a clean-up
rule, which belongs to the mod and goes with it. kiln.json's `impacts.orphanCleanup` (off by default) and
`staminaLifeTime` (on by default) are unchanged.

Server world only (a dedicated server, or the PC that hosts), tick thread. Capabilities: `impact.pool` (read, track),
`impact.end` (release, a track's clean-up): list them in `kiln.mod.json` `"features"` or check `Capabilities.Is` first
(KILN121). Kiln.Abilities in `KilnServices`. Without a server world's pool (a joined client, before the world runs, a
build without the signatures) the members throw `KilnUnavailableException` and `Pool` is null.

```csharp
// The game's generic melee hit (kiln.log names it in its orphan lines), and a projectile template this mod spawns
static readonly Guid MeleeHit = new("0c3a7176-9336-47a3-ae98-d9433ac5ffbb");
static readonly Guid MyBolt = new("6f1c2d3e-0000-4000-8000-000000000b01");

public override void OnLoad()
{
    // Watch it, and end each one the game can no longer end itself once its hit entity has been gone for 30 s
    var track = Abilities.Impacts.AutoRelease(MeleeHit, TimeSpan.FromSeconds(30));
    track.Orphaned += e => Context.Log.Info($"orphaned: {e.Instance} ({e.Reason}), made by {e.Instance.Root}");
    track.Released += e => Context.Log.Info($"ended: {e.Instance}");

    // Or decide per instance: a track with no rule only tells
    Abilities.Impacts.Track(MyBolt).Orphaned += e =>
    {
        if (e.Reason == ImpactOrphanReason.EntityGone && e.Instance.Release() != ImpactReleaseResult.Released)
            Context.Log.Warn($"could not end {e.Instance}");
    };

    // React to the pool itself
    Abilities.Impacts.WatchPressure(75).Crossed += e => Context.Log.Warn($"impact memory: {e.Pool}");
}
```

**Read.**
- `Abilities.Impacts.Pool` → `ImpactPool` (`Live`, `LivePeak`, `UsedBytes`, `PeakBytes`, `CapacityBytes`, `UsedPercent`,
  `PeakPercent`, `Tracks`), null when no server world's pool can be read. The capacity is bytes (16 MiB per server
  world): memory is the effective limit, about 1,200 to 1,600 leaked melee hits (about 10 KiB each), long before the
  game's 262,144 slots. `Abilities.Impacts.Available` says whether the
  members work now.
- `Abilities.Impacts.Live()` (every live instance), `Live(guid)` (one program's or template's), `Orphaned()`,
  `Get(impactId)` → `ImpactInstanceInfo`: `ImpactId`, `ProgramId` and `Program` (GUID), `Template` (the impact entity's
  template, read while that entity lived; `Guid.Empty` when Kiln did not see it), `TemplateName`, `DisplayName` and
  `DisplayNameSource` (never empty: the template's name, a name Kiln ships for the game's melee and stamina hits, else
  "Impact 0c3a7176"), `Self` (the impact entity), `Root` (its ImpactHierarchy root: the attacker, caster or owner),
  `Parent`, `Target` (its `TargetEntity`), `Flags`, `Fate` and `Reason`, `IsOrphaned`, `Age` (null when Kiln did not see
  it made), `OrphanedFor` (tracked instances), `Tracked`, `Instance` (the live `ImpactInstance` handle: its variables).
  Each listed instance costs a few component reads and a template lookup: call `Live()` when needed, not every step.
- `ImpactFate`: `Owned` (its impact entity's `Impact` names it: the game ends it when the entity goes), `Ending` (on the
  game's end list: gone in the game's next impact step), `Orphaned` (nothing names it: the game never ends it).
  `ImpactOrphanReason`: `EntityGone` (no entity of its entity's id is left: the melee leak of kiln#116), `ImpactGone` (an
  entity of that id lives without an `Impact` component: it was removed, or the id names another entity now; also an
  instance that never had an impact entity, `Self` none), `Replaced`
  (its entity lives and its `Impact` runs another instance).

**Track.** `Abilities.Impacts.Track(guid, options)`, `Track(templateName, options)` → `ImpactTracker` (`Key`,
`DisplayName`, `AutoRelease`, `AutoReleaseAfter`, `Active`, `Live()`, events `Orphaned` and `Released`, `Dispose()`).
The GUID is a program's (the one kiln.log names) or an impact template's (the entity template that runs it); Kiln tells
them apart from the world's ImpactRegistry. Kiln records each new instance it covers in the step after its creation (its
template, hierarchy and target while its entity lives), finds those already live within the next step (a pool walk,
then every 10 s; their template is not known when their entity is already gone), looks at them every 250 ms, and posts
`ImpactOrphanedEvent` (and the tracker's `Orphaned`, in the mod's context) once, the first time each one is orphaned. 64
tracks at most, every mod's together (`InvalidOperationException` beyond). A tracker belongs to the mod that made it and
goes when that mod unloads (Kiln.Abilities drops it, and the native service drops the mod's owner's tracks).

**Clean up.** Only an orphan whose impact entity is gone is ever ended, and only through the game's own end path.
- `Abilities.Impacts.Release(impactId)`, `Release(info)`, `ImpactInstanceInfo.Release()`, `ImpactInstance.Release()` →
  `ImpactReleaseResult`: `Released` (accepted), `AlreadyEnding`, `Owned` (its entity still runs it), `EntityAlive`
  (orphaned, but an entity of its entity's id lives: `Replaced` or `ImpactGone`), `NotSetUp` (not `Initialized`),
  `NotFound`. Kiln checks the instance at the call, with the check the game's own `Impact` destroy callback makes (the
  full id, generation included, and `Initialized`), and again (same id, program and entity, the entity still gone) in
  its next Pre, outside the game's step, where it makes the callback's call, `impact/ScheduleEnd`. The game's next
  impact step (DrainEnds, with impact_simulation's iterator) runs the instance's shutdown code (a single HALT for the
  melee hit) and frees its stack, data, hit memory and slot: `ImpactPool.Live` drops then. Instances are server-only and
  not replicated, so players see nothing change. `ImpactReleasedEvent` (`Instance`, `Track` null, `Step`) follows.
  Released from an `ImpactOrphanedEvent` handler, the call is made in the same Pre.
- A track's clean-up: `ImpactTrackOptions { AutoRelease = true, AutoReleaseAfter = wait }`, or
  `Abilities.Impacts.AutoRelease(guid, after)`. Kiln ends the track's orphans whose entity is gone once they have been
  orphaned that long (0: at the next look, within 250 ms), asking again right before the call whether an entity of the
  id lives, through the same path, and posts `ImpactReleasedEvent` with `Track` set and the tracker's `Released`.
  Several tracks covering one instance: the shortest wait ends it.
- Never an instance whose entity lives (dev32/out/rea-impacts/REPORT.md section 5). "Gone" means both kiln.spawn's
  lookup and kiln.world's entity table (two probes that agree) miss the id; where kiln.world reads no entities, kiln.spawn's
  word stands, and one kiln.world could not read counts as alive. What decides is read from the instance's slot right
  then (its program and its own impact entity), never what Kiln recorded earlier: a slot's id takes 128 generations and
  freed slots come back first, so an id held long enough names a newer instance, which is judged on its own. One its entity still runs would go
  inert: its `Impact.impactId` would name a freed slot that the game never sets up again (and after 128 reuses of the
  slot names another instance). An orphan with an entity of its id alive would run its shutdown code under a live
  owner: the shutdown code is what reverts an impact's attribute and skill changes, so ended equipment impacts strip
  the gear's stats. To end such an impact, end its entity (when it is your mod's: an entity it spawned); equipment,
  buffs and toggles belong to their own systems. Kiln never calls the game's EndInstance or FreeInstance (they need
  impact_simulation's iterator), never clears `ShutdownSheduled` (set but not yet listed is a state the game's next
  DrainEnds picks up), and changes no registered program (removing one under live instances orphans them).
- The re-measure on server 27235125 and client 27234833 ([impact RE](../../re/impact.md), section 10) shows
  `ScheduleEnd` checking the id's generation and the `ShutdownSheduled` flag first, and every other reader of an impact
  id doing nothing when its lookup misses: a stale or already ending id is safe, and an orphan whose entity is gone is
  freed whole.

**Pressure.** `Abilities.Impacts.WatchPressure(percent, rearmBelow)` → `ImpactPressureWatch` (`Percent`, `RearmBelow`,
event `Crossed`, `Dispose()`): `ImpactPoolPressureEvent` (`Pool`, `Threshold`) when the pool's bytes in use reach the
threshold, once per crossing; it fires again after the usage fell below `rearmBelow` (default 5 points under the
threshold). Kiln reads the pool every 12 steps (0.2 s with players, 0.5 s on an empty server) while a watch exists. The watch goes
with its mod.

**Costs.** With no track the createImpactInstance detour and the Pre are as before. With tracks: each new instance a track
may cover is looked at once in the next Pre (a kiln.spawn lookup and three component reads; 1,024 a step at most, the
walk finds the rest), the covered ones are looked at every 250 ms (one instance lookup and one component read each,
4,096 a look at most), and the pool is walked every 10 s (2,048 instances recorded a walk; the next walk goes on from
the slot where the last one stopped). Fixed tables (8,192 tracked instances, 1,024 notes, 1,024
release requests a step): no allocation in a step. Kiln.Abilities drains the notes in its tick with a fixed buffer.
kiln.log, once a minute while something happened: `impact tracks (server world): 1 tracks cover 37 live instances; since
the last line 12 tracked instances were seen orphaned, 12 ended by a track's release rule and 0 by a mod's release call`.
`<game>/kiln/control/impacts` `off` pauses tracking with the watch.

**Test kit.** `KilnHarness.Impacts`: `Add(program, template, ...)`, `Orphan(id, FakeImpactOrphan)`, `End(id)`, `Live`,
`Ended` (the instances Kiln put on the end list), `Available`, `CapacityBytes`, `BytesPerInstance`, `UsedBytes`. Tests:
`managed/tests/Kiln.Abilities.Tests/ImpactInstancesTests.cs`; the native rules: `native/services/abilities/tests/
impact_watch_test.cpp`.

Native (`kiln_abilities.h`, appended in 0.2.0-dev.32.37; check `header.size` >= 384): `impact_pool` (`KilnImpactPool`),
`impact_list` / `impact_get` (`KilnImpactInstance`, 88 bytes: fate `KILN_IMPACT_OWNED` / `_ENDING` / `_ORPHANED`, reason
`KILN_IMPACT_ORPHAN_*`), `impact_release` (`KILN_IMPACT_RELEASED` / `_RELEASE_ENDING` / `_RELEASE_OWNED` /
`_RELEASE_ENTITY_ALIVE` / `_RELEASE_NOT_SET_UP`),
`impact_track` (`KilnImpactTrack`: GUID, `release` = `1 << KILN_IMPACT_ORPHAN_ENTITY_GONE` or 0, `release_after_ms`) /
`impact_untrack`, `impact_notes` (`KilnImpactNote`: `KILN_IMPACT_NOTE_ORPHANED` / `_RELEASED`). All tick, outside a Kiln
native call.

## Costs and limits
- Without subscribers the hot paths are one atomic load each (createImpactInstance, runImpact, the three wrapped
  natives); since 0.2.0-dev.29 every native thunk also counts itself in and out (two atomic adds).
- The game's native registry takes 128 keys (half its capacity of 256; it cannot grow), 107 of them its own. Since
  0.2.0-dev.32.37 Kiln's natives take none: Kiln's routers do, one per argument count in use (at most 21), and every
  mod's natives together have 3936 slots, with no limit per mod ([Kiln's natives and the game's native
  registry](#kilns-natives-and-the-games-native-registry-since-020-dev3237)). Before, Kiln's built-ins and every mod's
  natives shared the 21 keys ("native registry full"). A native that was taken off keeps its slot for the rest of the
  process (its hash answers 0x1F); registering the same name again reuses it. A routed call costs a table read more
  than a direct one (no lock).
- A hold delays the first run of the held programs' new instances by one step; a managed native delays its ECALL by
  one step per call (a loop over 5 targets takes 5 steps; a synchronous native: all in one step); fire-and-forget work
  belongs in `kiln.Signal`.
- A synchronous native's handler holds up `impact_simulation`, and with it the server's step, for as long as it runs.
  Kiln's `createImpactInstance` and `runImpact` hooks wait at most about a millisecond for Kiln's lock: when another
  thread holds it longer, the new instance goes on without Kiln's per-instance work (no hold, no moved entity
  overrides, no Started event), and that instance's run waits one step.
- Programs are verified, never trusted: see the contract. A program is copied into memory that is never freed
  (running instances read their code live).
- Vanilla clients: tooltips and local prediction stay vanilla (a tweaked mana cost or damage shows vanilla numbers in
  the tooltip); new keys need Kiln + the mod on that client.

## Lab test
```sh
export KILN_OUT=<build dir>
dotnet build mods/tests/abilities-test/AbilitiesTest.csproj -c Release -o $KILN_OUT/mods/abilities-test --artifacts-path $KILN_OUT/dotnet
tools/deploy-server.sh ~/srv/enshrouded/labs/<lab> --policy any
mkdir -p ~/srv/enshrouded/labs/<lab>/kiln/data/kiln.abilities && touch ~/srv/enshrouded/labs/<lab>/kiln/data/kiln.abilities/selftest
tools/lab/lab.sh start <lab>
grep -a abilities-test ~/srv/enshrouded/labs/<lab>/kiln/logs/kiln.log    # ... summary: 73 PASS, 0 FAIL
```
It spawns Vukahs and explosions 40+ m from the copied world's flame altar and removes them. The natives v2 rows
(`NativesV2*.cs`, package 06c) run at the end, or alone with `kiln/data/abilities-test/natives-only`; with
`kiln/control/systems.parallel` they run a second time inside a forced-parallel window, and the unload, revive and
retirement rows need `mods/tests/natives-helper` deployed (built like abilities-test). Lab-only
`kiln/control/impact.unpin` (present at start, server build f0d824be only) clears the world's pin byte each Pre, so in
the parallel path `impact_simulation` runs on the game's workers (`LAB (kiln/control/impact.unpin)` in kiln.log); on
every observed dedicated server, host and client the byte is 1 and it runs on the world thread. The unpin rows need a
world of their own (a lab start of their own): a cleared pin, or a call off the world's thread, switches
`abilities.natives.ecs` off for the rest of that world (the serial condition), so the ECS bridge rows
(`mods/tests/natives-gen-test`, `blocks-abilities-test`'s Run rows, FrostMark) run in another start, with the pin as
the game sets it. The full player-free pass is two starts: natives-only with `systems.parallel`, `impact.unpin`,
`impact.lockhold` and `world-stop-row` (abilities-test, natives-helper, and blocks-abilities-test running beside them:
the probe row's count of calls on the game's workers is the game's split of impact_simulation's slice, which depends on
how much Impact work the world holds; blocks-abilities-test's scenarios spawn characters, enemies and hits, and without
them two starts put all 12 probe calls on the world thread; the row's line names the mods loaded), then the rest. With
`kiln/data/abilities-test/world-stop-row` the last row holds a handler and writes
`kiln/data/natives-helper/stop-request`: the shell running the lab then stops the server and reads the order of
`Hold let go` and `the server world stops with no Kiln native call inside` in kiln.log.

The review rows of dev.29 (natives-only with `systems.parallel`, `impact.unpin` and `world-stop-row`): `PASS with
impact_simulation unpinned in the forced window, sync native handlers run on the game's workers: 12 of 12 call(s) off
the tick thread`; `PASS unload asked for while natives-helper's handler is inside (thread: tick): the retirement waits
(nothing retired 1.5 s after the request), the handler finishes with its mod's own state (...), then the mod unloads
(63 ms later)`, the same for a reload with the handler on a worker, each with `the watchdog named the handler while it
was inside` and no call reaching the retired load afterwards; at the world's stop `Hold let go after 3.0 s`, then
`mods stopped 1391 ms after SIGINT`, then `the server world stops with no Kiln native call inside`. On a server the
host cannot take an unload, reload or stop while a handler is inside: the step waits for `impact_simulation`, wherever
it runs, and the host takes requests in Pre and Post. The gate's bounded wait and its deferral are covered by the host
tests (`natives_test` gates, `Kiln.Blocks.Tests` `NativesRetireTests`). The world's setup refusing a native accepted
earlier cannot happen on a dedicated server either (the world's natives are set up before mods load: such a
registration is refused at once, `Ok = false`); it is a client host's case (mods load in the main menu), covered by
`registration_test` and `NativesStateTests`.

The key path without a client: with `"labPort"` in the lab's `kiln/config/network.json`, a fake Kiln client
(tools/nettest's `Client`) that sends `CastRequest("firenova:fire-nova")` on `kiln:abilities` gets
`CastReply ok False reason 'no caster'` (the fake peer has no player entity) and `unknown ability 'nope:unknown'` for
an unknown id: request, server validation and reply work; the cast itself needs a player. In a client the
same mod only registers `/abt status|mana|day|night|vukah|boom|near|seq` for manual checks.

## In a client
Client 26404966 hosting the LOCAL slot 1 character's world offline (`saves: world loaded: slot 0x0002 (world1.ksd)`),
Kiln with FireNova, abilities-test (session commands through `kiln/control/console`, since offline sessions have no
chat) and impactsample.
- **On a client host**: the sigdb resolves unchanged, `the game's ImpactRegistry holds 571 programs (step 2); 3 Kiln
  program(s) from kiln.assets registered` (impactsample's), `instance layout ok`, impactsample's own checks PASS.
- **Key G**: `SESSION cast firenova:fire-nova by 1 (Key), paid 40 mana`, the ring of 7 Fireball explosions on screen,
  the HUD line `Fire Nova [G]: 4.5 s`, a second press gives the toast `Fire Nova: cooldown 3.8 s`. The console
  command `nova` casts too (`… (Command), paid 40 mana`; `/cast` right after: `busy casting`).
- **Damage and credit**: Kiln-spawned explosions collide and credit the root player
  (`applyDamage … attacker 1 target 6976 … result 1`, `damaged 6976 by 1`). Without a `Damage1` config they hit
  for **0** (a Kiln impact has no used item; a staff cast takes its damage from the spell's damageSetup), so FireNova
  passes `Damage1 = FireOnly(10)`: 16 per explosion on a Vukah (85→69→53→29, one crit).
- **Holds do not break collisions**: FireNova holds program 0x7a120ee8 for `ImpactStartingEvent`, and the held
  explosions still hit.
- **Per-cast tweak at night**: the same explosion `AttackMod 2 … damaged 7103 by 1: 111->79` (32) at 23:00 vs 16 at
  12:00.
- **ApplyBuff on the player**: the HUD shows "Healing Over Time" with its VFX and the health bar rises.
- **PlaySequence on the player**: the server sets the player's `Actor.sequenceRuntimeId` to the Fireball cast for
  about 10 steps, then it is cleared: no animation, no mana cost. Cause (docs/re/abilities.md §9):
  the cast's KeepAliveEvent at 0.2 s needs the held-input state InRangeCombat; `HoldInputs` (now the default) holds
  it. Emotes and melee attacks never needed it.
- Enemy attacks show in the same events: the Vukah's swing program 0c3a7176 `applyDamage … attacker 6976 target 1`.

## Client checklist (needs a joined or hosting player)
1. Fire Nova on G: mana −40, the ring of the game's Fireball explosions (VFX on a vanilla client too), enemies in the
   ring take damage credited to the caster (XP, the damage numbers), the caster is not hit; G again within 5 s: the
   "cooldown" toast; `/nova` from chat (also from a vanilla client).
2. Held instances and collisions: with a `ImpactStartingEvent` subscriber (FireNova holds program 0x7a120ee8), do a
   held explosion's first-step collision events still arrive (the enemy takes damage)? If not, per-cast damage tweaks
   belong in `Abilities.OnDamage` (synchronous, no hold).
3. At night FireNova doubles the Fireball explosions' AttackMod: compare the damage numbers with day.
4. `PlaySequence` on a player (`/abt seq greet|dance|fists|whirl|fireball|bow [nohold] [queue]`): done for the
   player's own vanilla client (emotes, whirl, held cast pose; above). Open: a second client watching, and a
   cast that fires the equipped spell (needs the used item in the trigger context).
5. A Kiln-spawned `Explosion_Player_Spell_Fireball_1` next to an enemy near the player (`/abt near`): damage, burn,
   kill credit to the root player.
6. impact-asm's ImpactSample: chain_explosion credited to the player, heal_over_time, signal_projectile.
7. `Abilities.UseItem` on a real player (0.2.0-dev.30.3, issue #110), compared with eating the same food by hand from the
   hotbar, on a dedicated server and in a hosted game: the item count in that slot goes down by exactly one, at the
   consume event and not at the call; the buff's values match a hand use (max health, regeneration and the rest of the
   tooltip, `PlayerStates.BuffsOf` remaining time and level); the client's buff bar shows the buff's effect lines and
   the full time (not half, as the issue saw with values written at `ImpactStartingEvent`); the player's own client
   and a second client see the eating animation; a drink (liquid sequence), a health potion (`SpawnImpact`) and a
   healing food (instant heal plus buff) behave as by hand; a use during an attack or while gliding is `Busy` and
   leaves the player as they were; a use while the player presses a hotbar key in the same step (which one wins).

## The contract (dev.27)

Kiln.Abilities follows [the API contract](../modding/contract.md). Server side (`[ServerOnly]` on the buff calls and
events, as dev.27's buff work set them).

- **Capabilities.** `kiln.abilities` and its sigdb features (`abilities.attributes`, `instances`, `natives`,
  `programs`, `sequences`), lowered when the service is not loaded; `abilities.buffs` and `abilities.buff_list`. All
  of them are reported at Kiln.Abilities' start, the first service tick (`AbilitiesStartup`), before a mod calls
  anything; `abilities.buffs` is refreshed every 25 steps and before each buff call.
- **Errors.** Without the service a call throws `KilnUnavailableException` naming `kiln.abilities` (a
  `NotSupportedException`, as before); `PlaySequence` on a build without sequences names `abilities.sequences`.
  Refusals of the native calls (`Natives.Register`, `Observe`, `Wrap`, config overrides) keep their
  `InvalidOperationException`.
- **Results.** `CastResult` implements `IKilnResult` (`BuffRemoveResult` already did).
- **Threads.** `[TickThreadOnly]` on the calls that touch the world or the game's registries (`RunImpact`,
  `RunProgram`, `Instance`, `SequenceOf`, `PlaySequence`, `ApplyBuff`, `Cast`, `OnDamage`, `Attributes`,
  `Programs.Register`/`Refresh`, `Natives.Register`/`Wrap`, `AbilityCast.Impact`/`PlaySequence`); `Available`,
  `Status`, `IdOf`, `HashOf` are `[AnyThread]`.
- **Events.** `Abilities.Attributes.Add` posts Kiln.Combat's `CombatChangedEvent` (`Attribute.Mana`, `Attribute.Stamina`,
  `Attribute.Health`, `Attribute.SpecialAbility`) when the value changed, as Kiln.Combat's attribute writes do;
  `ImpactInstance.Write` (and `Set`, the typed setters) posts `ImpactVariableChangedEvent` (new: `ImpactId`,
  `ProgramId`, `Self`, `Variable`, `Origin`) when the bytes changed. A write made by a handler while the event is
  dispatched waits for the next step, and an impact change that waited goes out only while the instance is the one
  written ([contract](../modding/contract.md#3-change-events)).
- **Not done in dev.27:** `PlaySequence` keeps its `bool`.
- Tested offline: `managed/tests/Kiln.Contract.Tests/Group8ContractTests.cs` and the conformance rules; the natives
  (sync natives, `[ImpactNative]`, attachments, typed declarations, the ECS bridge) on Kiln.TestKit's fake kiln.abilities
  in `managed/tests/Kiln.TestKit.Tests/ImpactNativesFakeTests.cs` (docs/kiln/modding/unit-tests.md#impact-natives).

## Read it back

What a mod sets here, it can read back by the same key (API contract, section 5; since 0.2.0-dev.33.23):

- `Abilities.PlaySequence(actor, sequence)` and `AbilityCast.PlaySequence` → `Abilities.SequenceOf(actor)`: the sequence the actor plays now, as the game keeps it (FNV-1a of its GUID): compare it with `Abilities.IdOf(sequence)`.
- `Abilities.AddHealingReceivedWhile(buff, share)` → `Combat.HealingReceivedOf(entity)`: the healing-received multiplier in force (every buff's share summed).
- `ImpactStartingEvent.Set(key, value)` → `ImpactStartingEvent.Instance.GetInt/GetBool/GetTime` (and `GetFloat` on the event).
- `DamageCall.Cancel()` → `DamageCall.Canceled` (new): true once a handler canceled the hit.
