# Abilities (Kiln.Abilities): part 1 of 3

## Abilities — The game's Impact VM for mods: observe its programs (instances, native calls), change them per cast (config values before an instance's first run, wrappers around...
- `static AddHealingReceivedWhile(BuffId buff, double share) -> IDisposable` `0.2.56` — While an entity has `buff`, the healing it receives changes by `share` (0.25 a quarter more, -0.5 half): one more...
- `static ApplyBuff(EntityId target, Guid buff, TimeSpan? duration = null, EntityId source = default(EntityId)) -> Task<EntityId>` — Applies a buff or debuff to an entity through the game's own applyBuff native (the path the game's programs use: the...
- `static ApplyBuffById(EntityId target, uint buffId, TimeSpan? duration = null, EntityId source = default(EntityId)) -> Task<EntityId>` `0.2.30` — Applies a buff or debuff by the game's buff id (`GameBuffs.Ids.X`, `EntityBuff.Id`; Rested is 0xcdbe9c80): the...
- `static ApplyBuffWithItem(EntityId target, Guid buff, uint itemId, TimeSpan? duration = null, EntityId source = default(EntityId)) -> Task<EntityId>` `0.2.47` — Requests a buff with a catalog item's stats and default duration, without using or consuming an inventory item.
- `static Available { get; } -> bool` — The service runs on this build.
- `static BuffsOf(EntityId entity) -> IReadOnlyList<EntityBuff>` `0.2.2` — Every buff on an entity (a player, a creature, an NPC), from the game's buff slots.
- `static Cast(EntityId caster, string abilityId, CastOrigin origin = CastOrigin.Server) -> CastResult` — Casts an ability for `caster` (a player or any actor with the attributes it costs): the same checks as a key press...
- `static CauseOf(EntityDamagedEvent hit) -> HitCause` `0.2.51` — Resolves the cause attribution (item id, skill id, kind, owner player, template, and non-null display name) for a...
- `static CauseOf(EntityHurtEvent hit) -> HitCause` `0.2.51` — Resolves the cause attribution for a pending hit event (`EntityHurtEvent`).
- `static CauseOf(EntityId attacker, EntityId source, uint impactId, uint programId = 0) -> HitCause` `0.2.51` — Resolves the cause attribution from raw hit identifiers (attacker entity, source/impact entity, impact instance id...
- `static CauseOf(in DamageCalculation hit) -> HitCause` `0.2.51` — Resolves the cause attribution inside a synchronous damage calculation callback.
- `static CooldownLeft(EntityId caster, string abilityId) -> TimeSpan` — The time left on `caster`'s cooldown for this ability; zero when there is none.
- `static Crit(EntityId entity) -> CritStats?` `0.2.35` — The caster's seven resolved critical-hit attributes, or null if any read fails.
- `static EnableOwnerResolution() -> void` `0.2.51` — Enables deterministic owner resolution for game-spawned allies, totems, skulls, buffs, and impacts, activating...
- `static readonly GenericImpactTemplate -> Guid` — The default template the game spawns for a SpawnImpact sequence event without its own template (an entity with only...
- `static GrantBuff(EntityId target, uint buffId, TimeSpan duration, EntityId source = default(EntityId)) -> Task<BuffGrant>` `0.2.32` — Gives `target` the buff `buffId` for `duration` as a share of the calling mod's own (Living Legends #31): the task...
- `static GrantBuffWith(EntityId target, uint buffId, TimeSpan duration, GrantOptions options) -> Task<BuffGrant>` `0.2.36` — `Abilities.GrantBuff` with options (`GrantOptions`): its source, and `GrantOptions.EndAtRejoin`, so a buff type the...
- `static GrantImmunity(EntityId target, BuffId buff) -> BuffImmunity` `0.2.56` — Makes `target` immune to `buff`: the game's applyBuff does not apply it (an enemy's attack, a debuff's follow-up, a...
- `static GrantImmunityForAll(BuffId buff) -> BuffImmunity` `0.2.56` — Makes every entity immune to `buff`, as `Abilities.GrantImmunity` does for one: the game's applyBuff applies it to...
- `static GrantsOf(EntityId target) -> IReadOnlyList<BuffGrant>` `0.2.32` — The grants on an entity that still hold (every mod's; `Abilities.GrantBuff`).
- `static HarvestSequenceOf(ItemId item) -> Guid?` `0.2.60` — The swing the game plays when a player chops a tree or mines with `item`, or null when the item is not such a tool.
- `static HashOf(string name) -> uint` — FNV-1a of a name (native hashes: "ApplyDamage" 0xb04d0e7a, "mymod.Chill").
- `static HeldPrograms { get; } -> IReadOnlyCollection<uint>` `1.0.0` — The programs `Abilities.HoldPrograms` holds for `ImpactStartingEvent`: the union of every filter in force, every...
- `static HoldPrograms(params uint[] programIds) -> IDisposable` — Holds only instances of these programs for `ImpactStartingEvent` (the union over all callers; no filter = every new...
- `static IdOf(Guid guid) -> uint` — FNV-1a of a GUID's bytes (program, sequence, skill ids).
- `static ImmunitiesInForce() -> IReadOnlyList<BuffImmunity>` `0.2.56` — The immunities in force (every mod's).
- `static Instance(uint impactId) -> ImpactInstance?` — A live instance by impact id (null when it does not exist).
- `static IsBuffSaved(uint buffId) -> bool` `0.2.36` — Whether the game saves buffs of this type with the character (Living Legends, PR #47 review): the type's `isSaved`...
- `static IsImmune(EntityId target, BuffId buff) -> bool` `0.2.56` — Whether an immunity (any mod's, of the entity or of every entity) keeps `buff` off `target` now.
- `static LastSequencePlay(EntityId actor) -> SequencePlayRecord?` `1.0.0` — The latest tracked outcome (`SequencePlayStatus.Pending`, `SequencePlayStatus.Started`, or...
- `static OnDamage(DamageHandler handler, int priority = 0) -> IDisposable` — Synchronous applyDamage hook (job thread): scale or cancel a program's hit before the game computes it (armour, crit...
- `static OnHitDealtWhile(BuffId buff, Action<BuffHitDealt> handler, HitDealtOptions? options = null) -> IDisposable` `0.2.56` — Runs `handler` for the hits dealt by whoever has `buff`: a player, a creature or an NPC, on its tick-thread...
- `static OwnerPlayerOf(EntityId entity) -> EntityId` `0.2.51` — Resolves the transitive owning player of `entity` through captured spawn chains (`Spawn.OwnerPlayerOf`), snapshotted...
- `static PlaySequence(EntityId actor, Guid sequence, SequenceOptions options) -> bool` — Starts an existing action sequence with explicit options (see the other overload); false for every refusal...
- `static PlaySequence(EntityId actor, Guid sequence, bool abortCurrent = true) -> bool` — Starts an existing action sequence (its animation state, VFX/SFX notifies, timed SpawnImpacts, costs and ability...
- `static ProgramOf(EntityId entity) -> uint` — The program id of an entity's Impact component (FNV of its program GUID), 0 if none.
- `static Register(AbilityDefinition definition) -> AbilityHandle` — Registers a scripted ability (see `AbilityDefinition`).
- `static Registered { get; } -> IReadOnlyList<AbilityDefinition>` — Every registered ability.
- `static RemoveBuff(EntityId target, Guid buff) -> Task<BuffRemoveResult>` `0.2.2` — Takes a buff off an entity (a player, a creature, an NPC) through the game's own removeBuff native, the call the...
- `static RemoveBuff(EntityId target, uint buffId) -> Task<BuffRemoveResult>` `0.2.2` — Takes a buff off an entity by its id (`GameBuffs.Ids.X`, `EntityBuff.Id`): the game's removeBuff only hashes the...
- `static RemoveBuffs(EntityId target, BuffSlots slots) -> Task<IReadOnlyList<BuffRemoveResult>>` `0.2.56` — Cleanses an entity: takes off every buff it has in `slots` (`BuffSlots.Debuff`: every debuff...
- `static RemoveBuffsTagged(EntityId target, BuffTag tag, BuffSlots slots = BuffSlots.Debuff | BuffSlots.TerrainDebuff) -> Task<IReadOnlyList<BuffRemoveResult>>` `0.2.56` — Cleanses an entity of one kind of buff: takes off every buff it has in `slots` (the debuffs unless told otherwise)...
- `static RenewBuff(EntityId target, uint buffId, TimeSpan duration, EntityId source = default(EntityId)) -> Task<EntityId>` `0.2.31` — Sets a buff's time left to `duration` from now, with no gap: the buff stays on, its effects with it, and its end...
- `static ResetCooldown(EntityId caster, string abilityId) -> void` — Ends `caster`'s cooldown for this ability at once.
- `static RunImpact(Guid template, WorldPosition position, ImpactOptions? options = null) -> Task<EntityId>` — Spawns an impact template (a projectile, explosion or zone that has an Impact component) at `position` and binds it...
- `static RunImpact(string template, WorldPosition position, ImpactOptions? options = null) -> Task<EntityId>` — Spawns an impact template (a projectile, explosion or zone that has an Impact component) at `position` and binds it...
- `static RunProgram(Guid program, WorldPosition position, ImpactOptions? options = null) -> Task<EntityId>` — Runs a program (a game's or one Kiln registered) on the game's generic impact entity at `position`: the entity gets...
- `static SequenceOf(EntityId actor) -> (uint Sequence, long TriggerTime, int CallIndex)?` — The actor's current action sequence: (sequence id = FNV-1a of the ActorSequenceResource GUID, trigger time in ECS...
- `static Status { get; } -> AbilitiesStatus?` — kiln.abilities' state and counters, or null when it is not loaded.
- `static TryPlaySequence(EntityId actor, Guid sequence, SequenceOptions options) -> SequencePlayResult` `0.2.61` — Starts an action sequence as `Abilities.PlaySequence` does and says what happened.
- `static UseItem(EntityId player, SlotId slot) -> ItemUseResult` `0.2.13` — The player uses the consumable in `slot` the way the game does when they use it from the hotbar: the item's own...
- `static WatchBuffs(EntityId entity) -> IDisposable` `0.2.56` — Also watches `entity` (a creature, an NPC) for `BuffGainedEvent` and `BuffEndedEvent`: players in game are always...

## Abilities.Attributes — Health, mana, stamina and the special-ability charge of an entity, through the game's attribute system (writes re-run its formulas; replicated to clients like the...
- `static Add(EntityId entity, AbilityResource resource, int delta) -> bool` — Adds `delta` (negative to spend) through the game's attribute code.
- `static Get(EntityId entity, AbilityResource resource) -> int?` — The current value, or null when the entity has no such attribute.
- `static Get(EntityId entity, string component, uint attribute) -> int?` — Any attribute by component and attribute id (e.g. "Mana", 0x6aa2574e).
- `static GetFloat(EntityId entity, string component, uint attribute) -> float?` `0.2.35` — Reads attributes the game stores as floats (crit chance, crit damage); `Attributes.Get` returns their bit pattern.
- `static Max(EntityId entity, AbilityResource resource) -> int?` — The maximum, or null when unknown.

## Abilities.Impacts `0.2.56` — The server world's impact instances (since 0.2.0-dev.32.37, kiln#116): read them and the pool, track the instances of a program or a template, hear when one is...
- `static AutoRelease(Guid programOrTemplate, TimeSpan after = default(TimeSpan)) -> ImpactTracker` — A track whose clean-up ends its orphans whose impact entity is gone by itself, once they have been orphaned for...
- `static Available { get; } -> bool` — The instance members work now: kiln.abilities has them, the build has the pool's and the end path's signatures, and...
- `static Get(uint impactId) -> ImpactInstanceInfo?` — One live instance by id; null when there is none.
- `static Live() -> IReadOnlyList<ImpactInstanceInfo>` — Every live instance of the server world, in the pool's order.
- `static Live(Guid programOrTemplate) -> IReadOnlyList<ImpactInstanceInfo>` — The live instances of one program or template (its GUID).
- `static Orphaned() -> IReadOnlyList<ImpactInstanceInfo>` — The orphaned instances now (`ImpactInstanceInfo.IsOrphaned`).
- `static Pool { get; } -> ImpactPool?` — The pool now; null when `Impacts.Available` is false.
- `static Release(ImpactInstanceInfo instance) -> ImpactReleaseResult` — Ends one instance through the game's own end path, when nothing else would: an orphan whose impact entity is gone...
- `static Release(uint impactId) -> ImpactReleaseResult` — Ends one instance through the game's own end path, when nothing else would: an orphan whose impact entity is gone...
- `static Track(Guid programOrTemplate, ImpactTrackOptions? options = null) -> ImpactTracker` — Tracks the instances of an impact program or an impact template (its GUID: the program GUID kiln.log names, or the...
- `static Track(string templateName, ImpactTrackOptions? options = null) -> ImpactTracker` — Tracks a template by name (`Spawn.Lookup`).
- `static WatchPressure(double percent, double? rearmBelow = null) -> ImpactPressureWatch` — Watches the pool's usage: `ImpactPoolPressureEvent` (and `ImpactPressureWatch.Crossed`) when it reaches `percent` of...

## Abilities.Natives — The game's natives and Kiln's: list them, add managed natives, observe or wrap vanilla ones.
- `static All { get; } -> IReadOnlyList<ImpactNativeInfo>` — Every native in the server world's registry (the game's 107 plus Kiln's).
- `static Attach(uint program, string native, NativeStage stage, NativeWrapHandler handler, uint site = 0, int priority = 0) -> AttachResult` `0.2.4` — Attaches `handler` to the calls of the game's native `native` made by program `program` (at call site `site`), at...
- `static Declare(string fullName, int argc) -> void` — Declares a native from a mod's impact/natives.json before it is registered, so programs that call it pass the...
- `static DeclareTyped(string fullName, params NativeArg[] args) -> void` `0.2.4` — Declares Kiln native `fullName` with the type of each argument (since 0.2.0-dev.29; what a `"sync": true` entry of a...
- `static NameOf(uint hash) -> string` — The name of the native with this hash (the game's or Kiln's); `0x<hash>` when it is unknown or kiln.abilities is not...
- `static Observe(string nameOrHash) -> void` — Observes a vanilla native: its calls arrive as `ImpactNativeEvent` (applyDamage, applyBuff and spawnEntity are...
- `static Register(string name, int argc, NativeHandler handler) -> uint` — Registers a managed native "\<modid>.`name`" (hash = FNV-1a-32 of the full name; ECALL it from a program).
- `static RegisterSync(string name, int argc, NativeSyncHandler handler) -> NativeResult` `0.2.4` — Registers a synchronous native "\<modid>.`name`" (hash = FNV-1a-32 of the full name): `handler` runs inside the...
- `static StateOf(uint hash) -> NativeState` `0.2.4` — Where the Kiln native `hash` stands (any thread): one registered before the server world existed waits for it...
- `static Usage { get; } -> NativeUsage?` `0.2.56` — How Kiln's natives stand in the game's native registry (any thread), or null without a kiln.abilities of...
- `static Wrap(string nameOrHash, NativeWrapHandler handler, int priority = 0) -> IDisposable` — Wraps a vanilla native: `handler` runs synchronously on the game's job thread for every call, before the game's...

## Abilities.Programs — The game's ImpactRegistry: list, inspect and add programs (keen::ImpactProgram blobs, e.g. from tools/impact).
- `static Count { get; } -> int` — The number of programs in the game's ImpactRegistry; 0 when kiln.abilities is not loaded.
- `static IdOf(Guid program) -> uint` — The id of a program: FNV-1a of its GUID's bytes.
- `static Info(uint id) -> ImpactProgramInfo?` — A program's description; null when kiln.abilities is not loaded or no program has this id.
- `static Refresh() -> int` — Lists kiln.assets' ImpactProgram resources again and registers the new ones.
- `static Register(byte[] blob) -> uint` — Like `Programs.Register`, without the waiting flag.
- `static Register(byte[] blob, out bool waiting) -> uint` — Verifies and inserts a program blob (copied).
- `static Variables(uint id) -> IReadOnlyList<ImpactVariable>` — The variables of a program; empty when there are none or no program has this id.

## Abilities.SpecialAbility `0.2.56` — The game's own "special ability full" notification: what makes the weapon glow and play its sound when focus reaches its max.
- `static Available { get; } -> bool` — True when kiln.special_ability is here and the game's test resolved on this build.
- `const Capability = "abilities.special_full" -> string` — The capability row: `abilities.special_full`.
- `static CopyRecent(Span<SpecialAbilityFull> destination, ref ulong cursor) -> int` — Copies the notifications after `cursor` (oldest first, as many as fit; the newest 64 are kept) and moves `cursor` to...
- `static Fire(EntityId entity, SpecialAbilityWorld world) -> void` — Makes the game send its own notification for `entity` in `world` the next time its focus update runs for it (every...
- `static FireLocal() -> void` — On a game client: the local player's weapon glow and sound, as when focus fills (`SpecialAbility.Fire` on the...
- `static UnavailableReason { get; } -> string` — Plain-word reason why `SpecialAbility.Available` is false; empty when available.

## AbilitiesStatus — Counters of kiln.abilities (diagnostics).
- `AbilitiesStatus(bool Natives, bool Programs, bool Instances, bool Attributes, int VanillaNatives, int NativeCapacity, int KilnNatives, int ProgramsTotal, int ProgramsKiln, int HeldNow, uint Interest, ulong InstancesCreated, ulong InstancesHeld, ulong OverridesApplied, ulong OverridesMismatched, ulong Runs, ulong NativeCalls, ulong NativeCallsObserved, ulong Signals, ulong ManagedCalls, ulong ManagedSuspends, ulong EventsDelivered, ulong EventsDropped, ulong WrapCalls, ulong ProgramsRefused, ulong Step)`
- `AttachmentsActive { get; init; } -> int` `0.2.4` — Attachments checked and taking calls (since 0.2.0-dev.29).
- `AttachmentsOff { get; init; } -> int` `0.2.4` — Attachments that take no call: their program is not loaded or does not call the native there (checked again whenever...
- `AttachmentsPending { get; init; } -> int` `0.2.4` — Attachments whose program and site are not checked yet (no server world's programs yet); since 0.2.0-dev.29, 0 with...
- `Attributes { get; init; } -> bool` — Attribute reads and writes work (`Attributes`).
- `EventsDelivered { get; init; } -> ulong` — Events delivered to the listener.
- `EventsDropped { get; init; } -> ulong` — Events lost because the event queue was full or its lock could not be taken in time.
- `HeldNow { get; init; } -> int` — Instances held for event handlers right now (`ImpactStartingEvent`).
- `Instances { get; init; } -> bool` — The hooks on instance creation and first run are on: observing, config overrides and holds work.
- `InstancesCreated { get; init; } -> ulong` — Impact instances created.
- `InstancesHeld { get; init; } -> ulong` — Instances held for the listener, counted since start.
- `Interest { get; init; } -> uint` — The event kinds the listener asks for now, as a bit mask: one bit per kind, and bit 31 asks to hold new instances.
- `KilnNatives { get; init; } -> int` — Live Kiln natives: the built-in and the managed ones.
- `ManagedCalls { get; init; } -> ulong` — Calls of managed Kiln natives handed to the listener.
- `ManagedSuspends { get; init; } -> ulong` — Times a program's call of a managed native suspended again while its answer was still pending.
- `NativeCalls { get; init; } -> ulong` — Calls of the vanilla natives Kiln wraps.
- `NativeCallsObserved { get; init; } -> ulong` — Native calls reported to the listener as events (`ImpactNativeEvent`).
- `NativeCapacity { get; init; } -> int` — The native registry's capacity (256).
- `Natives { get; init; } -> bool` — The native registry was captured and Kiln's natives and wrappers are registered.
- `OverridesApplied { get; init; } -> ulong` — Config overrides written into a variable.
- `OverridesMismatched { get; init; } -> ulong` — Config overrides that wrote nothing: no variable matched, or the size did not fit.
- `Programs { get; init; } -> bool` — The game's ImpactRegistry is reachable: program lookup and registration work.
- `ProgramsKiln { get; init; } -> int` — Programs Kiln inserted.
- `ProgramsRefused { get; init; } -> ulong` — Program registrations refused: the verifier said no, or the GUID belongs to a game program or to another Kiln program.
- `ProgramsTotal { get; init; } -> int` — Programs in the ImpactRegistry.
- `Runs { get; init; } -> ulong` — Calls of the game's run-impact function that Kiln saw.
- `Signals { get; init; } -> ulong` — `kiln.Signal` calls.
- `Step { get; init; } -> ulong` — The server world's step when the status was read.
- `VanillaNatives { get; init; } -> int` — Natives the game registered (107 on svn 1285601).
- `WrapCalls { get; init; } -> ulong` — Calls handed to `Natives.Wrap` handlers.

## AbilityCast — One cast of an ability (server, tick thread).
- `Ability { get; } -> AbilityDefinition` — The ability being cast.
- `At(TimeSpan sinceStart) -> Task` — Completes on the tick thread once `sinceStart` has passed since the cast started.
- `Caster { get; } -> EntityId` — The caster.
- `CasterPosition { get; } -> WorldPosition` — Where the caster stood when the cast started.
- `CasterYaw { get; } -> float` — The caster's yaw in degrees when the cast started.
- `Damage(EntityId target, int amount, DamageOptions? options = null) -> Task<HitResult>` — Damages an entity as the caster (kiln.combat: a real engine hit with kill credit).
- `Impact(string template, WorldPosition? at = null, ImpactConfigs? configs = null) -> Task<EntityId>` — Spawns an impact template bound to the caster (`Abilities.RunImpact`), at `at` or the cast's `AbilityCast.Position`.
- `Origin { get; } -> CastOrigin` — How the cast was started.
- `PlaySequence(Guid sequence, bool abortCurrent = true) -> bool` — Plays an existing action sequence on the caster (`Abilities.PlaySequence`).
- `Position { get; } -> WorldPosition` — The point the ability aims at.
- `StartedMs { get; } -> long` — When the cast started, as `Environment.TickCount64` milliseconds: the time base of `AbilityCast.At`.
- `Step { get; } -> ulong` — The sim step the cast started in.
- `Target { get; } -> EntityId` — The target entity (NearestEnemy: the enemy; Self: the caster; Forward: none).

## AbilityCastedEvent — A scripted ability was cast (cost paid, cooldown started; its OnCast is running).
- `Cast { get; } -> AbilityCast` — The cast.
- `Paid { get; } -> AbilityCost` — What the cast cost: the cost as `AbilityCastEvent` left it.

## AbilityCastEvent — A scripted ability is about to be cast (all checks passed, nothing paid yet).
- `Cast { get; } -> AbilityCast` — The cast that is about to start.
- `Cost { get; set; } -> AbilityCost` — What the cast will cost: the ability's cost at first.
- `Reason { get; set; } -> string` — The refusal text the caster gets when a handler cancels the event.

## AbilityCost — What an ability costs: mana, stamina and special-ability charge (attribute points; the game's own costs come from the same attributes).
- `AbilityCost()`
- `AbilityCost(int Mana = 0, int Stamina = 0, int Special = 0)`
- `Deconstruct(out int Mana, out int Stamina, out int Special) -> void`
- `Equals(AbilityCost other) -> bool`
- `IsFree { get; } -> bool` — True when no part is above 0.
- `Mana { get; init; } -> int` — Mana points.
- `static readonly None -> AbilityCost` — No cost.
- `static OfMana(int n) -> AbilityCost` — A cost of `n` mana.
- `static OfSpecial(int n) -> AbilityCost` — A cost of `n` special-ability charge.
- `static OfStamina(int n) -> AbilityCost` — A cost of `n` stamina.
- `static operator !=(AbilityCost left, AbilityCost right) -> bool`
- `static operator +(AbilityCost a, AbilityCost b) -> AbilityCost` — Adds the costs part by part.
- `static operator ==(AbilityCost left, AbilityCost right) -> bool`
- `Special { get; init; } -> int` — Special-ability charge.
- `Stamina { get; init; } -> int` — Stamina points.

## AbilityDefinition — A scripted ability.
- `CanCast { get; init; } -> Func<AbilityCast, string?>?` — An extra check before the cost is paid: return a refusal reason, or null to allow.
- `CastSequence { get; init; } -> Guid?` — An existing action sequence (ActorSequenceResource GUID) the caster plays when the cast starts: its animation...
- `CastTime { get; init; } -> TimeSpan` — Cast lock: the caster cannot start another Kiln ability for this long (it does not lock the game's own attacks).
- `ChatCommand { get; init; } -> string?` — A chat command that casts it (without the prefix, e.g. "nova"); null = only `/cast <id>`.
- `Cooldown { get; init; } -> TimeSpan` — Kiln's cooldown per caster (the game has no cooldown system for players).
- `Cost { get; init; } -> AbilityCost` — What the cast costs; default free.
- `DefaultKey { get; init; } -> string?` — The client's default key ("G", "Shift+F"); null = no key binding.
- `Description { get; init; } -> string?` — A line about the ability; the key's description on the Keys page.
- `DescriptionIn(string? language) -> string?` `0.2.71` — Its description in a game language, chosen as `AbilityDefinition.NameIn` chooses: its `AbilityDefinition.Texts`...
- `DisplayName { get; init; } -> string?` — A name for players.
- `Id { get; init; } -> string` — "\<modid>:\<name>", e.g. "firenova:fire-nova".
- `Name { get; } -> string` — `AbilityDefinition.DisplayName`, or `AbilityDefinition.Id` when it has none.
- `NameIn(string? language) -> string` `0.2.71` — Its name in a game language (`"fr-fr"`, `"de"`: `Game.Language` on a client, `Players.LanguageOf` for a player on...
- `OnCast { get; init; } -> Func<AbilityCast, Task>` — The effect (server, tick thread).
- `PlayersOnly { get; init; } -> bool` — Only players may cast it through keys and commands (server code may cast for any actor).
- `Range { get; init; } -> double` — Metres: how far ahead `AbilityTargeting.Forward` aims, and how far `AbilityTargeting.NearestEnemy` looks.
- `Targeting { get; init; } -> AbilityTargeting` — Where the ability aims.
- `Texts { get; init; } -> IReadOnlyDictionary<string, ItemTexts>?` `0.2.71` — Texts per language: `["fr"] = new ItemTexts { Name = "Boule de feu", Description = "..." }`, `["de"] = ...` (keys as...

## AbilityHandle — A registered ability; dispose to take it off (also when the mod unloads).
- `Definition { get; } -> AbilityDefinition` — The ability's definition.
- `Dispose() -> void` — Takes the ability off: its key binding, HUD line and chat command go with it.

## AbilityResource — A resource attribute an ability can cost or change.
enum: Health, Mana, Stamina, SpecialAbility

## AbilityTargeting — Where an ability aims.
enum: Self, Forward, NearestEnemy

## AttachResult `0.2.4` — What `Natives.Attach` did: `AttachResult.Ok` with the `AttachResult.Handle` that detaches it, or why not (`AttachResult.Reason`: program not loaded, site not found, a...
- `AttachResult(bool Ok, string? Reason, NativeAttachment? Handle)`
- `Handle { get; init; } -> NativeAttachment?` — Dispose to detach (also when the mod unloads); null when not `Ok`.
- `Ok { get; init; } -> bool` — The handler is attached.
- `Reason { get; init; } -> string?` — Why not; null when `Ok`.

## BuffEndedEvent `0.2.56` — A buff or debuff an entity had at the previous step is gone: it ran out (`BuffEndReason.Expired`), was taken off (`BuffEndReason.Removed`: cured, cleansed, removed by...
- `Buff { get; } -> BuffId` — The buff.
- `Mod { get; } -> string?` — The id of the mod whose `Abilities.RemoveBuff` took it off; null for every other end (the game's, an immunity's...
- `Reason { get; } -> BuffEndReason` — Why it ended.
- `Slot { get; } -> BuffSlots` — Where it sat (one flag of `BuffSlots`).
- `Target { get; } -> EntityId` — The entity the buff was on.

## BuffEndReason `0.2.56` — Why a buff ended (`BuffEndedEvent.Reason`).
enum: Expired, Removed, TargetGone

## BuffGainedEvent `0.2.56` — An entity got a buff or debuff it did not have at the previous step: any source (an enemy's attack, a food, a potion, the game's own programs, `Abilities.ApplyBuff`).
- `Buff { get; } -> BuffId` — The buff (`BuffId.DisplayName` is its name: "Hemotoxin").
- `BuffEntity { get; } -> EntityId` — The game's buff entity (its program runs there); none when the slot named none.
- `Level { get; } -> int` — Its level; 0 when the game has not filled it in yet, as with `BuffGainedEvent.Remaining`.
- `Remaining { get; } -> TimeSpan?` — Its time left when Kiln saw it.
- `Slot { get; } -> BuffSlots` — Where it sits: one of `BuffSlots.Food`, `BuffSlots.Buff`, `BuffSlots.Debuff`, `BuffSlots.Rested`...
- `Target { get; } -> EntityId` — The entity that got the buff (a player, a creature, an NPC).

## BuffGrant `0.2.32` — One mod's share of a buff on an entity (`Abilities.GrantBuff`): ending it ends only this share.
- `Active { get; } -> bool` — The grant still holds: not removed, its time not out, its mod, its target and its world still there.
- `BuffId { get; } -> uint` — The game's buff id (`GameBuffs.Ids.X`, `EntityBuff.Id`).
- `Ended { get; } -> Task<BuffGrantEnd>` `0.2.36` — Completes once, when the grant ends, with why (Living Legends, PR #47 review): a mod awaits it instead of reading...
- `Owner { get; } -> ModInfo?` — The mod whose grant it is (null: Kiln's own or a test's).
- `Remaining { get; } -> TimeSpan` — This grant's own time left (`TimeSpan.Zero` once it has ended).
- `Remove() -> Task<BuffRemoveResult>` — Ends this grant.
- `Renew(TimeSpan duration) -> Task<EntityId>` — This grant gets `duration` from now, with no gap (as `Abilities.RenewBuff`): the buff's end becomes the latest end...
- `Target { get; } -> EntityId` — The entity that has the buff.

## BuffGrantEnd `0.2.36` — Why a `BuffGrant` ended (`BuffGrant.Ended`).
enum: Expired, Removed, TakenOff, OwnerUnloaded, TargetGone, WorldEnded

## BuffHitDealt `0.2.56` — A hit dealt by the holder of a buff, for `Abilities.OnHitDealtWhile`.
- `Buff { get; } -> BuffId` — The buff.
- `Count { get; } -> int` — Which hit of this application of the buff it is: 1 for the first.
- `Hit { get; } -> EntityDamagedEvent` — The hit itself: its amount, its kinds (`EntityDamagedEvent.Attacks`), where it landed.
- `Holder { get; } -> EntityId` — Who has the buff and dealt the hit (the hit's root attacker: the player, the creature).
- `Last { get; } -> bool` — The application's last hit: `HitDealtOptions.Hits` are used (with `HitDealtOptions.Consume` the buff is taken off...
- `Target { get; } -> EntityId` — What was hit: the creature (for a hit on its weak spot, the creature: `EntityDamagedEvent.RootTarget`).

## BuffImmunity `0.2.56` — An immunity to one buff or debuff (`Abilities.GrantImmunity`, `Abilities.GrantImmunityForAll`): while it holds, the game's applyBuff does not apply the buff to the...
- `Active { get; } -> bool` — True while it holds.
- `BlocksApplication { get; } -> bool` — True while the game's applyBuff is refused for it (the attachment on the game's applyBuff native is on: capability...
- `Buff { get; } -> BuffId` — The buff the target is immune to.
- `Dispose() -> void` — Ends the immunity (any thread; the entity can get the buff again from the next application).
- `EndedBy { get; } -> BuffImmunityEnd?` — Why it ended; null while `BuffImmunity.Active`.
- `ForEveryEntity { get; } -> bool` — True for `Abilities.GrantImmunityForAll`: no entity gets the buff.
- `Owner { get; } -> string?` — The id of the mod that granted it; null when Kiln did, outside any mod.
- `Target { get; } -> EntityId` — The immune entity; `EntityId.None` for an immunity of every entity (`BuffImmunity.ForEveryEntity`).

## BuffImmunityEnd `0.2.56` — Why an immunity ended (`BuffImmunity.EndedBy`).
enum: Disposed, OwnerUnloaded, TargetGone, WorldEnded

## BuffRemovedEvent `0.2.2` — A buff was taken off an entity through `Abilities.RemoveBuff`: the game's removeBuff said it removed it.
- `Buff { get; } -> uint` — The buff's id (FNV-1a of its GUID).
- `Mod { get; } -> string?` — The id of the mod that removed it; null when Kiln did, outside any mod.
- `Target { get; } -> EntityId` — The entity the buff was on.

## BuffRemoveResult `0.2.2` — The answer to `Abilities.RemoveBuff`: whether the game's removeBuff took the buff off.
- `Buff { get; } -> uint` — The buff's id (FNV-1a of its GUID).
- `Ok { get; } -> bool` — True when the game removed the buff.
- `Reason { get; } -> string?` — Why nothing was removed; null when `BuffRemoveResult.Ok`.
- `Target { get; } -> EntityId` — The entity the buff was taken from.

## BuffTag `0.2.56` — What kind of buff a buff is: poison, fire, frost, slow, bleed, shroud, stun, wet, or a mod's own tag.
- `BuffTag()` — A tag by its name: a premade's (`"poison"`) or a mod's own (`"arcane-burn"`); case and the spaces around it do not...
- `BuffTag(string name)` — A tag by its name: a premade's (`"poison"`) or a mod's own (`"arcane-burn"`); case and the spaces around it do not...
- `static readonly Bleed -> BuffTag` — Bleed: Bleeding.
- `DisplayName { get; } -> string` — The tag as players read it, never null or empty: Kiln's name for a premade ("Poison"), else the name in words...
- `Equals(BuffTag other) -> bool`
- `static readonly Fire -> BuffTag` — Fire: Burning, Ablaze, Burning Bright, Shroud Fire, Shroud Burn.
- `static readonly Frost -> BuffTag` — Frost: the Frost Slow debuffs.
- `static implicit operator BuffTag(string name) -> BuffTag` — A tag by name, as `Kiln.BuffTag`.
- `IsNone { get; } -> bool` — True for `default`: no tag.
- `Name { get; } -> string` — The tag's name, lower case (`"poison"`); "" for `default`.
- `static operator !=(BuffTag left, BuffTag right) -> bool`
- `static operator ==(BuffTag left, BuffTag right) -> bool`
- `static readonly Poison -> BuffTag` — Poison: the game's Poisoned debuffs and Hemotoxin.
- `static readonly Shroud -> BuffTag` — Shroud: a debuff of the Shroud (Shroud Fatigue, In Deadly Shroud, Shroud Fire, the Fell Curse).
- `static readonly Slow -> BuffTag` — Slow: a debuff that lowers movement speed (frost, mud, tar, bile).
- `static readonly Stun -> BuffTag` — Stun: the game's Stunned marker (the stun itself is the hit's reaction).
- `static TryParse(string? name, out BuffTag tag) -> bool` — `Kiln.BuffTag` that answers false instead of throwing.
- `static readonly Wet -> BuffTag` — Wet: Wet and Soaked.

## BuffTags `0.2.56` — The tags of buffs: which buffs are poison, fire, frost, slow, bleed, shroud, stun or wet.
- `static Add(BuffId buff, BuffTag tag) -> IDisposable` — Gives `buff` the tag `tag` (a game buff Kiln's table misses, a mod's own buff, a tag of the mod's own such as...
- `static Has(BuffId buff, BuffTag tag) -> bool` — True when `buff` has `tag`.
- `static Known { get; } -> IReadOnlyList<BuffTag>` — The tags Kiln names (`BuffTag.Poison` ...
- `static Of(BuffId buff) -> IReadOnlyList<BuffTag>` — Every tag of `buff`: Kiln's (from the game's data, or its game name's), then those mods added, each once.
- `static Tagged(BuffTag tag) -> IReadOnlyList<BuffId>` — Every buff Kiln's table and the mods tag with `tag` (a buff tagged only through its game name at run time, such as a...

## CastOrigin — How a cast was started.
enum: Key, Command, Server

## CastResult — The outcome of a cast request.
- `CastResult(bool Ok, string? Reason, TimeSpan CooldownLeft, AbilityCast? Cast = null)`
- `Cast { get; init; } -> AbilityCast?` — The cast; null when it was refused.
- `CooldownLeft { get; init; } -> TimeSpan` — A cast: the cooldown now running.
- `Ok { get; init; } -> bool` — True when the cast started.
- `Reason { get; init; } -> string?` — Why it was refused; null when `Ok`.
- `static Refused(string reason, TimeSpan cooldown = default(TimeSpan)) -> CastResult` — A refusal with a reason, and the cooldown left when that is why.

## CombatPreview `0.2.34` — Read-only previews of combat: `CombatPreview.PreviewSpell` (GitHub issue 166).
- `static Context(EntityId actor) -> CombatPreviewContext?` — The context of `actor` now: the revision of the worn gear (each item, its level, unlocked enhancements and gem), the...
- `static PreviewSpell(EntityId actor, ItemInstanceRef staff, ItemId spell, int spellRank, SpellTargetProfile target, ulong expectedContextRevision) -> SpellCombatPreview` — What a cast of `spell` with the owned `staff` would deal, the staff substituted into the caster's context of...
- `static PreviewSpellInstance(EntityId actor, ItemInstanceRef staff, ItemInstanceRef spell, SpellTargetProfile target, ulong expectedContextRevision) -> SpellCombatPreview` `1.0.0` — What a cast of the owned `spell` instance with the owned `staff` would deal, using the spell instance's exact level...

## CombatPreviewContext `0.2.34` — The caster's context a preview is evaluated against: one revision of the worn gear, the held item, the talents and the effects.
- `CombatPreviewContext(EntityId Actor, ulong Revision, int WornItems, int Talents, int Effects)`
- `Actor { get; init; } -> EntityId` — The caster.
- `Effects { get; init; } -> int` — How many effects are on the caster.
- `Revision { get; init; } -> ulong` — The revision: any change of those parts is another (a 64-bit hash of their canonical bytes).
- `Talents { get; init; } -> int` — How many talents are unlocked.
- `WornItems { get; init; } -> int` — How many equipment slots hold an item.

## CritStats `0.2.35` — A caster's resolved critical-hit attributes, read by `Abilities.Crit`.
- `CritStats()`
- `CritStats(float Chance, float MeleeAdder, float RangedAdder, float MagicAdder, float VsSoakedAdder, float DamageMod, float DamageModVsSoaked)`
- `Chance { get; init; } -> float` — Generic critical chance, already clamped by the game to its maximum before the adders.
- `ChanceFor(bool melee, bool ranged, bool magic, bool soaked) -> float` — Adds the independently selected category and soaked bonuses to `CritStats.Chance`, without clamping.
- `DamageMod { get; init; } -> float` — The game's generic raw critical factor, not a multiplier of the final hit.
- `DamageModVsSoaked { get; init; } -> float` — Additional raw critical factor against a soaked target.
- `FactorFor(bool soaked) -> float` — The game's raw critical factor: `CritStats.DamageMod` plus `CritStats.DamageModVsSoaked` when soaked.
- `MagicAdder { get; init; } -> float` — Additional chance for a magic hit.
- `MeleeAdder { get; init; } -> float` — Additional chance for a melee hit.
- `RangedAdder { get; init; } -> float` — Additional chance for a ranged hit.
- `VsSoakedAdder { get; init; } -> float` — Additional chance against a soaked target.

## DamageCall — A synchronous applyDamage call (job thread): change it before the game applies it, or cancel it.
- `Attacker { get; } -> EntityId` — The attacker (argument 1).
- `AttackMod { get; set; } -> float` — The attack multiplier (variable AttackMod, 1.0 by default).
- `Cancel() -> void` — The hit does not happen: the program gets 0 and the game's applyDamage does not run.
- `Canceled { get; } -> bool` `0.2.71` — True once a handler canceled the hit (`DamageCall.Cancel`, this handler's or an earlier one's): the game's...
- `Damage { get; set; } -> DamageSetup` — The damage setup argument (per-type factors), when connected.
- `HasAttackMod { get; } -> bool` — True when this call site passes an AttackMod.
- `ImpactId { get; } -> uint` — The id of the instance whose program made the call.
- `ProgramId { get; } -> uint` — The id of that instance's program.
- `Self { get; } -> EntityId` — The entity the program runs on.
- `Target { get; } -> EntityId` — The target (argument 2).

## DamageHandler — A handler of `Abilities.OnDamage`: runs synchronously on the game's job thread for every applyDamage call.
- `Invoke(ref DamageCall call) -> void`

## DamageSetup — Damage per type, the engine's DamageSetup variable (52 bytes).
- `DamageSetup()`
- `DamageSetup(float Cut, float Pierce, float Blunt, float Fire, float Ice, float Fog, float Lightning, float Healing, float Poison, float Wood, float Stone, float Metal, float Explosion)`
- `Blunt { get; set; } -> float` — The factor for blunt damage.
- `Cut { get; set; } -> float` — The factor for cut damage.
- `Explosion { get; set; } -> float` — The factor for explosion damage.
- `Fire { get; set; } -> float` — The factor for fire damage.
- `static FireOnly(float f) -> DamageSetup` — A setup with fire set to `f` and every other factor 0.
- `Fog { get; set; } -> float` — The factor for fog damage.
- `Healing { get; set; } -> float` — The factor for healing.
- `Ice { get; set; } -> float` — The factor for ice damage.
- `static IceOnly(float f) -> DamageSetup` — A setup with ice set to `f` and every other factor 0.
- `Lightning { get; set; } -> float` — The factor for lightning damage.
- `Metal { get; set; } -> float` — The factor for metal damage.
- `Pierce { get; set; } -> float` — The factor for pierce damage.
- `Poison { get; set; } -> float` — The factor for poison damage.
- `Scaled(float k) -> DamageSetup` — Every factor multiplied by `k`.
- `Stone { get; set; } -> float` — The factor for stone damage.
- `Total { get; } -> float` — The sum of all factors.
- `Wood { get; set; } -> float` — The factor for wood damage.

## EntityBuff `0.2.2` — A buff on an entity: a player, a creature or an NPC (the game keeps them in the entity's BuffContainer, on the server).
- `EntityBuff(uint Id, string Slot, TimeSpan? Remaining = null, int Level = 0)`
- `Buff { get; } -> BuffId` `0.2.56` — The buff as a typed handle (`BuffId`: its `BuffId.DisplayName`, the same id as `EntityBuff.Id`).
- `DisplayName { get; } -> string` `0.2.32` — The name players see for the buff, never null or empty (since 0.2.0-dev.31.35): the game's text of its name (in the...
- `DisplayNameIn(string? language) -> string` `0.2.32` — The buff's name in `language` ("de-de"; null or "" for the game's text language), as `EntityBuff.DisplayName`.
- `DisplayNameSource { get; } -> DisplayNameSource` `0.2.32` — Where `EntityBuff.DisplayName` comes from.
- `Has(BuffTag tag) -> bool` `0.2.56` — True when the buff has `tag` (`b.Has(BuffTag.Poison)`).
- `Id { get; init; } -> uint` — The game's BuffTypeId: FNV-1a of the buff's GUID (`GameBuffs.Ids.X`, `Abilities.IdOf`).
- `Is(Guid buff) -> bool` — True for this buff's GUID (its id is FNV-1a of the GUID).
- `Is(uint id) -> bool` — True for this buff id.
- `IsIn(BuffSlots slots) -> bool` `0.2.56` — True when the buff sits in one of `slots` (`IsIn(BuffSlots.Debuff)`).
- `Level { get; init; } -> int` — Its level, when known.
- `Remaining { get; init; } -> TimeSpan?` — Time left, when known.
- `Slot { get; init; } -> string` — The game's BuffSlotType name: "Food", "Buff", "Debuff", "Rested", "TerrainDebuff".
- `Tags { get; } -> IReadOnlyList<BuffTag>` `0.2.56` — What kind of buff it is (`BuffTags.Of`): poison, fire, frost, slow, bleed, shroud, stun, wet, or a mod's own tag...

## EquippedGem `0.2.5` — A gem whose effect runs for a player now: the game spawned its impact entity.
- `EquippedGem(EntityId Player, GemImpactSlot Slot, SocketedGem Socket, EntityId Impact)`
- `Impact { get; init; } -> EntityId` — The gem's impact entity the game spawned.
- `Player { get; init; } -> EntityId` — The player.
- `Slot { get; init; } -> GemImpactSlot` — The equipment impact slot the gem's item is in.
- `Socket { get; init; } -> SocketedGem` — The gem in its socket, with the item that carries it.

## ExplosionLook `0.2.56` — What an explosion looks and sounds like: the game's own explosion it borrows.
enum: Tnt, Barrel, BombCrate, Fireball, IceBolt, Meteor, Mine, None

## ExplosionLooks `0.2.56` — Names of `ExplosionLook` for players.
- `static DisplayName(this ExplosionLook look) -> string` — The look's name for players, in English, never null or empty ("TNT blast", "Fireball").

## ExplosionPath `0.2.56` — Which way an explosion was made (`ExplosionResult.Path`).
enum: Carrier, Exact

## ExplosionResult `0.2.56` — What `Explosions.Explode` did.
- `ExplosionResult(bool Exploded, ExplosionPath Path)`
- `Carrier { get; init; } -> string` — The game's explosion template it used, by its debug name ("Explosion_Player_Tool_TNT_T1"); empty for...
- `DisplayName { get; init; } -> string` — The look's name for players (`ExplosionLooks.DisplayName`), or `Explosion` when unspecified.
- `Entity { get; init; } -> EntityId` — The blast's entity: the game's explosion (`ExplosionPath.Carrier`) or Kiln's program (`ExplosionPath.Exact`); none...
- `Exploded { get; init; } -> bool` — The blast was started.
- `HitRadius { get; init; } -> float` — The radius the blast hits within, in metres.
- `LookEntity { get; init; } -> EntityId` — The look's entity for an `ExplosionPath.Exact` blast (a show only), else none.
- `Path { get; init; } -> ExplosionPath` — How it was made.
- `Reason { get; init; } -> string` — What happened, in plain words, never null.
- `Refusal { get; init; } -> TerrainRefusal` — Why it did not start.
- `Terrain { get; init; } -> TerrainDamageResult?` — The crater's result, or null when none was asked for.

## Explosions `0.2.56` — Explosions at any position: the game's own blast with your damage, push, reaction, debuff and owner, an optional crater, and what it looks like.
- `static CarrierFor(ExplosionLook look, float radius) -> (string Template, float HitRadius)?` — The game's explosion `Explosions.Explode` uses for `look` and `radius` (the one closest in size): its template's...
- `static Explode(WorldPosition at, ExplosionSpec spec) -> Task<ExplosionResult>` — An explosion at `at`.
- `const ExplosionsPerTick = 16 -> int` — Explosions one mod starts in one server step; more wait for the next steps.
- `const GuardCarrierCapability = "abilities.explosion_guard.carrier" -> string` `0.2.61` — The capability row of `ExplosionSpec.Blockable` on the `ExplosionPath.Carrier` path (since 0.2.0-dev.33.3)...
- `const GuardExactCapability = "abilities.explosion_guard.exact" -> string` `0.2.61` — The capability row of `ExplosionSpec.Blockable` on the `ExplosionPath.Exact` path (since 0.2.0-dev.33.3)...
- `const LargeRadiusLimit = 16 -> float` — The largest radius with `ExplosionSpec.AllowLargeRadius`, in metres.
- `const MaxRadius = 8 -> float` — The largest radius by default, in metres (a crater of 8 m is about 17,000 cells).
- `const MinRadius = 0.5 -> float` — The smallest explosion radius, in metres.
- `const MinTerrainRadius = 0.25 -> float` — The smallest crater radius, in metres.
- `const QueueLimit = 256 -> int` — Explosions (and, apart, blasts) of one mod that may wait at once; one more is refused (`TerrainRefusal.Budget`).
- `const TerrainBlastsPerTick = 8 -> int` — Craters (and `Terrain.Damage` blasts) one mod starts in one server step; more wait.

## ExplosionSpec `0.2.56` — An explosion for `Explosions.Explode`.
- `AllowLargeRadius { get; init; } -> bool` — Lets `ExplosionSpec.Radius` (and the crater's) go up to `Explosions.LargeRadiusLimit`.
- `Blockable { get; init; } -> bool?` `0.2.61` — Whether a guarding target can block the hits (since 0.2.0-dev.33.3).
- `Damage { get; init; } -> DamageSetup` — The damage of each hit (`ExplosionSpec.DefaultDamage` by default), in points, not factors: with no item behind the...
- `Debuff { get; init; } -> Guid?` — A buff each landed hit also applies (a buff GUID, as `Abilities.ApplyBuff` takes), or null.
- `DebuffDuration { get; init; } -> TimeSpan` — How long `ExplosionSpec.Debuff` (or `ExplosionSpec.DebuffId`) lasts; zero = the game's 12 seconds.
- `DebuffId { get; init; } -> BuffId?` — `ExplosionSpec.Debuff` named by the game's buff id rather than a GUID (since 0.2.0-dev.32.37)...
- `static readonly DefaultDamage -> DamageSetup` — The damage a blast deals when the spec gives none: 150 explosion and 40 fire, about a first-tier bomb's hit.
- `DisplayName { get; } -> string` `0.2.61` — A name for players and logs, never null or empty: the look and the radius ("TNT blast, 2.5 m").
- `ExactRadius { get; init; } -> bool` — Hit exactly within `ExplosionSpec.Radius` with Kiln's program instead of the game's explosion closest in size...
- `HitsOwner { get; init; } -> bool` — The owner is hit too.
- `Look { get; init; } -> ExplosionLook` — What it looks and sounds like.
- `NoiseRange { get; init; } -> float` — How far creatures hear it, in metres (the game's explosions: 35).
- `Owner { get; init; } -> EntityId` — Who caused it: kill credit, the friends it spares, and (for the crater) the base permissions it obeys.
- `PushBack { get; init; } -> PushBack` — How hard a hit pushes.
- `Radius { get; init; } -> float` — How far the blast reaches, in metres (0.5 to `Explosions.MaxRadius`, 2.5 by default).
- `Reaction { get; init; } -> HitReaction` — How a hit creature staggers.
- `Targets { get; init; } -> ExplosionTargets` — Whom it hits.
- `Terrain { get; init; } -> TerrainBlast?` — A crater at the centre, or null for none (the default).

## ExplosionTargets `0.2.56` — Whom an explosion hits.
enum: NotFriends, Everyone

## GemAttribution `0.2.51` — Provenance tying a damage hit, buff, or entity back to the player and socketed gem that caused it.
- `DisplayName { get; } -> string` — Readable display name of the gem (never null).
- `Gem { get; } -> EquippedGem` — The socketed gem and slot metadata.
- `Info { get; } -> GemInfo?` — Static catalog details of the gem, or null when the gem item is unknown locally.
- `Kind { get; } -> GemDamageKind` — How the gem caused the damage (direct impact, lingering buff, spawned hazard, summoned creature, or mod trigger).
- `OriginEntity { get; } -> EntityId` — The gem impact, buff entity, spawned hazard, or summoned creature directly behind the hit (`EntityId.None` when...
- `Player { get; } -> EntityId` — The player wearing the gem that caused the effect.

## GemConfigValue `0.2.5` — One config of a gem's impact program.
- `GemConfigValue(uint Id, string? Alias, string Kind, double Value, double? ScaleFactor)`
- `Alias { get; init; } -> string?` — The config's alias in the shared vocabulary (`ImpactConfigIds`); null when it has none.
- `Id { get; init; } -> uint` — The config's id.
- `Kind { get; init; } -> string` — The config type, for example `ScaledSint32` or `BuffType`.
- `ScaleFactor { get; init; } -> double?` — The level scaling of a scaled config; null for an unscaled one.
- `Text { get; init; } -> string?` — The value as kiln.gamedata writes it when it is not a number: a GUID (a buff, a template), an enum name (`Big`)...
- `Value { get; init; } -> double` — The base value; 0 when the value is not a number (see `GemConfigValue.Text`).

## GemCost `0.2.5` — An amount of one item: what a forge action costs, or what Recycle gives.
- `GemCost()`
- `GemCost(ItemId Item, int Count)`
- `Count { get; init; } -> int` — How many; 0 is nothing.
- `static Free { get; } -> GemCost` — Nothing.
- `IsFree { get; } -> bool` — True when this is nothing.
- `Item { get; init; } -> ItemId` — The item.

## GemCraftAction `0.2.5` — A Shroud Forge's gem actions (the game's `WeaponGemActionType`).
enum: Socket, Unsocket, Upgrade, Recycle

## GemCraftedEvent `0.2.5` — A forge action happened: a player's own (after the game committed it) or one of `Gems`' calls, `Gems.ReturnSocketedGems` included (Unsocket, no forge).
- `Action { get; } -> GemCraftAction` — The action.
- `ByCode { get; } -> bool` — True for a call of `Gems`, false for a player's own forge action.
- `Carrier { get; } -> ItemInstanceRef` — The item with the socket; none for a loose gem.
- `Forge { get; } -> EntityId` — The forge; none for `Gems.ReturnSocketedGems`' forgeless return.
- `Gem { get; } -> ItemInstanceRef` — The gem.
- `Involves(EntityId entity) -> bool` — Whether the event is about `entity`: the player, the forge, the carrier or the gem.
- `LevelAfter { get; } -> int` — The gem's level after (Recycle: 0).
- `LevelBefore { get; } -> int` — The gem's level before.
- `Paid { get; } -> GemCost` — What the player paid.
- `Player { get; } -> EntityId` — The player.
- `Received { get; } -> GemCost` — What the player got (Recycle).
- `Result { get; } -> GemCraftResult` — What happened.
