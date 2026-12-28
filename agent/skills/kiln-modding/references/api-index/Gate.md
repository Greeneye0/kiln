# Gate (Kiln.Gate)

## AssetRegistry `1.0.0` — References to the game's and the mods' assets (models, textures, materials, sounds, VFX, animations, impact programs, icons, UI images, other resources and content...
- `static readonly Kind -> GateField<string>` — What the asset is.
- `static readonly Layers -> GateField<long>` — How many layers (mods' and Kiln's registrations) the asset has now; the last one is served, a generation-1 layer...
- `static readonly Loaded -> GateField<long>` — One scalar of a loaded resource a run-time writer changed in place (a hosted ShroudForge package through...
- `const Name = "assets" -> string` — The registry's name: `assets`.
- `static readonly Override -> GateField<string>` — A layer: the asset whose bytes this one serves instead (another asset of the same kind), or a file of the writing...
- `static readonly Source -> GateField<string>` — Where the served bytes come from: game (the game's archive, no layer served), file (a mod's file), code (a mod's...
- `static readonly UsedBy -> GateField<string>` — What Kiln knows references the asset: the references Kiln's services declared over it (a VFX block over its...

## CharacterState `1.0.0` — One character's live values while it plays on this server: its progression (level, experience, skill points, skill nodes), its knowledge, Kiln's per-player rules and...
- `static AddExperience(GateKey key, long amount, long? source = null) -> GateAction` — Grants experience the way the game's quest rewards do: the game counts it in its next step and levels up.
- `static readonly AirJumpsUsed -> GateField<int>` — How many of the character's jumps in the air it has used since it last stood on the ground (0: none; a jump from the...
- `static readonly Experience -> GateField<int>` — Experience into the current level.
- `static readonly ExperienceNeeded -> GateField<int>` — What the current level needs for the next one (0 until the game has set it).
- `static GiveSkillPoints(GateKey key, long points) -> GateAction` — Gives skill points as the game's own skill-point knowledge (+1 each, as many as the game has).
- `static readonly GliderBlocked -> GateField<bool>` — Whether the game does not let the character's glider open right now.
- `static GrantKnowledge(GateKey key, long id, long? value = null) -> GateAction` — Grants a knowledge entry through the game's knowledge path.
- `static readonly Health -> GateField<int>` — The character's health: creatureState.health of the entity it plays is this value (playerState claims a player's...
- `static readonly Knowledge -> GateField<string>` — The knowledge entries the character knows (GameKnowledgeId).
- `static readonly Level -> GateField<int>` — The character level.
- `static Lock(GateKey key, long node, bool? force = null) -> GateAction` — Locks a skill node (or one level of it).
- `const Name = "playerState" -> string` — The registry's name: `playerState`.
- `static readonly Nodes -> GateField<string>` — The unlocked skill nodes (SkillNodeId; a node with levels is listed once, whatever its level).
- `static readonly OutsideCountdown -> GateField<double>` — Seconds left before the game takes a character who is outside the world's bounds back.
- `static readonly PendingFallDamage -> GateField<double>` — What a fall that is about to hurt would take, as a fraction of the character's health (1 = all of it).
- `static Respec(GateKey key) -> GateAction` — Every skill node back, free, as the game's own reset at login.
- `static RevokeKnowledge(GateKey key, long id) -> GateAction` — Takes a knowledge entry back.
- `static readonly SkillPoints -> GateField<int>` — Skill points available: the total less what the unlocked nodes cost (negative: over budget, the next join gives back...
- `static readonly SkillPointsTotal -> GateField<int>` — Skill points from the level and from skill-point knowledge.
- `static Unlock(GateKey key, long node, bool? force = null) -> GateAction` — Unlocks a skill node (or one more level of a node with levels) through the game's own unlock, with its link and cost...
- `static readonly UpdraftUsed -> GateField<bool>` — Whether the glider's updraft is used up until the character stands on the ground again.

## CharacterState.Attributes `1.0.0` — The `attributes` fields.
- `static readonly BodyHeat -> GateField<double>` — The character's body heat: creatureState.attributes.bodyHeat of the entity it plays is this value (one stack, kept...
- `static readonly Mana -> GateField<double>` — The character's mana: creatureState.attributes.mana of the entity it plays is this value (one stack, kept by character).
- `static readonly Oxygen -> GateField<double>` — The character's oxygen: creatureState.attributes.oxygen of the entity it plays is this value (one stack, kept by...
- `static readonly Stamina -> GateField<double>` — The character's stamina: creatureState.attributes.stamina of the entity it plays is this value (one stack, kept by...

## CharacterState.RootMotionScale `1.0.0` — The `rootMotionScale` fields.
- `static readonly X -> GateField<double>` — How far the character's own animations move it sideways, seen from the character, as a multiple: 1 = as the...
- `static readonly Y -> GateField<double>` — How far the character's own animations move it up and down, as a multiple: 1 = as the animation was made, 0 = not at...
- `static readonly Z -> GateField<double>` — How far the character's own animations move it ahead and back, seen from the character, as a multiple: 1 = as the...

## CharacterState.Rules `1.0.0` — The `rules` fields.
- `static readonly BuildCost -> GateField<double>` — x what placing takes (1 = the game's; 0 = free).
- `static readonly BuildOutsideBases -> GateField<bool>` — Build outside a base's zone (BUILD_OUTSIDE_BASES).
- `static readonly BuildRefund -> GateField<double>` — x what dismantling gives back (1 = the game's).
- `static readonly DigDamage -> GateField<double>` — x the damage a player's tools deal to terrain and blocks (1 = the game's).
- `static readonly Flight -> GateField<bool>` — The character flies (CHARACTER_FLIGHT).
- `static readonly FlyAnywhere -> GateField<bool>` — Building fly mode outside bases (kiln.rules FLY_ANYWHERE).
- `static readonly FreeCrafting -> GateField<bool>` — Crafting pays nothing (FREE_CRAFTING).
- `static readonly GlideBoost -> GateField<bool>` — Gliding like a plane (GLIDE_BOOST).
- `static readonly GlideSteer -> GateField<bool>` — The glider's pitch is steered (GLIDE_STEER).
- `static readonly GlideUnlimited -> GateField<bool>` — Gliding costs no stamina (GLIDE_UNLIMITED).
- `static readonly IgnoreBasePermissions -> GateField<bool>` — Build in other players' bases (IGNORE_BASE_PERMISSIONS).
- `static readonly IgnoreEnemies -> GateField<bool>` — Build with enemies nearby (IGNORE_ENEMIES).
- `static readonly IgnoreNoBuildZones -> GateField<bool>` — Build in no-build zones (IGNORE_NO_BUILD_ZONES).
- `static readonly IgnoreOccupied -> GateField<bool>` — Place where something already is (IGNORE_OCCUPIED, the cursor's "not enough free space").
- `static readonly IgnoreShroud -> GateField<bool>` — Build inside the Shroud (IGNORE_SHROUD).
- `static readonly IgnoreSurfaceAngle -> GateField<bool>` — Place on surfaces of any angle (IGNORE_SURFACE_ANGLE, the cursor's "surface angle not suitable").
- `static readonly IgnoreTerrainMaterial -> GateField<bool>` — Place on any terrain material (IGNORE_TERRAIN_MATERIAL, the cursor's "terrain material unsuited").
- `static readonly IgnoreTooFar -> GateField<bool>` — Build farther away than the game's reach (IGNORE_TOO_FAR, the cursor's "too far").
- `static readonly IgnoreWater -> GateField<bool>` — Build in water (IGNORE_WATER, the cursor's "cannot be placed in water").
- `static readonly KeepConsumables -> GateField<bool>` — Arrows, thrown items, food and potions are not used up (KEEP_CONSUMABLES).
- `static readonly Noclip -> GateField<bool>` — The character moves through terrain, blocks and props (NOCLIP).
- `static readonly NoGlider -> GateField<bool>` — The glider cannot be opened (NO_GLIDER).
- `static readonly ShroudFreeze -> GateField<bool>` — The Shroud timer does not drain and the Shroud cannot kill (SHROUD_FREEZE).

## CharacterState.Velocity `1.0.0` — The `velocity` fields.
- `static readonly X -> GateField<double>` — The character's velocity along x (across the ground), in metres a second.
- `static readonly Y -> GateField<double>` — The character's velocity up (negative: falling), in metres a second.
- `static readonly Z -> GateField<double>` — The character's velocity along z (across the ground), in metres a second.

## ClientSkillCache `1.0.0` — A joined client's read-only copy of the local player's skill tree as the game client holds it (kiln.skills.client): a view of server-owned data.
- `const Name = "clientSkills" -> string` — The registry's name: `clientSkills`.
- `static readonly Nodes -> GateField<int>` — Skill nodes in the client's copy.
- `static readonly Ready -> GateField<bool>` — The tree was read in this client session.

## ClientStationCache `1.0.0` — A joined client's read-only copy of the game client's own station cache (kiln.stations.client): a view of server-owned data.
- `static readonly Count -> GateField<int>` — Stations the client's cache holds.
- `const Name = "clientStations" -> string` — The registry's name: `clientStations`.
- `static readonly Ready -> GateField<bool>` — The cache was read in this client session.

## CreatureState `1.0.0` — One creature's, NPC's or player's live values on the server: health, attributes, god mode, kiln.creatures' per-entity values, its relations, and the actions that...
- `static AcquireControl(GateKey key, string? request = null) -> GateAction` — Takes a control lease of its body (kiln.creature_control).
- `static AssignRoutine(GateKey key, string plan) -> GateAction` — Gives a villager a routine plan (kiln.routines, wire format 1).
- `static Damage(GateKey key, long amount, GateKey? attacker = null, string? reaction = null, long? pushBack = null, double? aggro = null, bool? silent = null, bool? noCredit = null, bool? forceInterrupt = null) -> GateAction` — Deals damage as a real hit of the game's (health change, killing blow, hit reaction, damage numbers, kill credit to...
- `static readonly DamageFactor -> GateField<double>` — The factor on the damage it deals (1 = as made).
- `static readonly Dead -> GateField<bool>` — The game's dead state as its death check leaves it at the next step (health below 1: dead or dying).
- `static readonly Faction -> GateField<string>` — Its faction: who it fights and who fights it.
- `static Heal(GateKey key, long amount) -> GateAction` — Heals up to its maximum, silently (no hit event), as Combat.Heal.
- `static readonly Health -> GateField<int>` — Health points now (the engine's integers; the HUD shows these).
- `static readonly HealthMax -> GateField<int>` — The computed maximum health (level, gear, buffs).
- `static readonly Invulnerable -> GateField<bool>` — Kiln's god mode: damage hits on it are dropped before they apply and other health losses are restored before the...
- `static Kill(GateKey key, GateKey? attacker = null, bool? noCredit = null) -> GateAction` — Kills with a hit of exactly its health (a killing blow; kill credit for the attacker), as Combat.Kill.
- `static readonly Level -> GateField<int>` — Its level (health follows through the game's own scaling). kiln.creatures' owner layers (the level of CreatureRef)...
- `const Name = "creatureState" -> string` — The registry's name: `creatureState`.
- `static ReleaseControl(GateKey key) -> GateAction` — Gives a control lease of its body back (kiln.creature_control).
- `static RemoveRoutine(GateKey key) -> GateAction` — Takes a villager's routine away (kiln.routines).
- `static ResumeRoutine(GateKey key) -> GateAction` — Lets a villager go on with its routine (kiln.routines).
- `static Say(GateKey key, long tag, long? ms = null) -> GateAction` — Says one of Kiln's lines in the game's own speech bubble over a friendly NPC (kiln.npcspeech).
- `static readonly Scale -> GateField<double>` — Its uniform scale (its model and its collision).
- `static readonly SpeedFactor -> GateField<double>` — The factor on all its movement speeds against the values before the first change (1 = unchanged).
- `static SurvivorRequest(GateKey key, string request) -> GateAction` — Asks the game's roster for a survivor change: a bed, a base (kiln.survivors).
- `static readonly XpFactor -> GateField<double>` — The factor on the XP of its kill (1 = the template's).

## CreatureState.Attributes `1.0.0` — The `attributes` fields.
- `static readonly BodyHeat -> GateField<int>` — Body heat now (players).
- `static readonly Mana -> GateField<int>` — Mana now (players, and a few creatures).
- `static readonly Oxygen -> GateField<int>` — Oxygen now (players and most creatures).
- `static readonly ShroudTime -> GateField<int>` — Remaining whole seconds on the server.
- `static readonly Stamina -> GateField<int>` — Stamina now (creatures and players).

## CreatureState.DeathLoot `1.0.0` — The `loot` fields.
- `static readonly Disabled -> GateField<bool>` — No random loot at its death.

## CreatureState.Relations `1.0.0` — The `relations` fields.
- `static readonly Ancients -> GateField<string>` — What it does toward the ancients faction (kiln.npcai's entity row): game (the game decides), hostile, friendly or...
- `static readonly AutomatedPlayer -> GateField<string>` — What it does toward the automatedPlayer faction (kiln.npcai's entity row): game (the game decides), hostile...
- `static readonly Cyclops -> GateField<string>` — What it does toward the cyclops faction (kiln.npcai's entity row): game (the game decides), hostile, friendly or...
- `static readonly Drak -> GateField<string>` — What it does toward the drak faction (kiln.npcai's entity row): game (the game decides), hostile, friendly or neutral.
- `static readonly Environment -> GateField<string>` — What it does toward the environment faction (kiln.npcai's entity row): game (the game decides), hostile, friendly or...
- `static readonly FarmAnimal -> GateField<string>` — What it does toward the farmAnimal faction (kiln.npcai's entity row): game (the game decides), hostile, friendly or...
- `static readonly Fogger -> GateField<string>` — What it does toward the fogger faction (kiln.npcai's entity row): game (the game decides), hostile, friendly or neutral.
- `static readonly HitAll -> GateField<string>` — What it does toward the hitAll faction (kiln.npcai's entity row): game (the game decides), hostile, friendly or neutral.
- `static readonly HitOthers -> GateField<string>` — What it does toward the hitOthers faction (kiln.npcai's entity row): game (the game decides), hostile, friendly or...
- `static readonly Player -> GateField<string>` — What it does toward the player faction (kiln.npcai's entity row): game (the game decides), hostile, friendly or neutral.
- `static readonly PlayerAlly -> GateField<string>` — What it does toward the playerAlly faction (kiln.npcai's entity row): game (the game decides), hostile, friendly or...
- `static readonly Scavenger -> GateField<string>` — What it does toward the scavenger faction (kiln.npcai's entity row): game (the game decides), hostile, friendly or...
- `static readonly Skeleton -> GateField<string>` — What it does toward the skeleton faction (kiln.npcai's entity row): game (the game decides), hostile, friendly or...
- `static readonly Vukah -> GateField<string>` — What it does toward the vukah faction (kiln.npcai's entity row): game (the game decides), hostile, friendly or neutral.
- `static readonly WildBeast -> GateField<string>` — What it does toward the wildBeast faction (kiln.npcai's entity row): game (the game decides), hostile, friendly or...
- `static readonly Wildlife -> GateField<string>` — What it does toward the wildlife faction (kiln.npcai's entity row): game (the game decides), hostile, friendly or...

## CreatureState.Resist `1.0.0` — The `resist` fields.
- `static readonly Blunt -> GateField<double>` — The share of blunt damage it takes (1 = normal, 0 = immune, 2 = double).
- `static readonly Cut -> GateField<double>` — The share of cutting damage it takes (1 = normal, 0 = immune, 2 = double).
- `static readonly Explosion -> GateField<double>` — The share of explosion damage it takes (1 = normal, 0 = immune, 2 = double).
- `static readonly Fire -> GateField<double>` — The share of fire damage it takes (1 = normal, 0 = immune, 2 = double).
- `static readonly Ice -> GateField<double>` — The share of ice damage it takes (1 = normal, 0 = immune, 2 = double).
- `static readonly Lightning -> GateField<double>` — The share of lightning damage it takes (1 = normal, 0 = immune, 2 = double).
- `static readonly Metal -> GateField<double>` — The share of metal damage it takes (1 = normal, 0 = immune, 2 = double).
- `static readonly Physical -> GateField<double>` — The share of physical damage as a whole it takes (1 = normal, 0 = immune, 2 = double).
- `static readonly Pierce -> GateField<double>` — The share of piercing damage it takes (1 = normal, 0 = immune, 2 = double).
- `static readonly Poison -> GateField<double>` — The share of poison damage it takes (1 = normal, 0 = immune, 2 = double).
- `static readonly Shroud -> GateField<double>` — The share of shroud (fog) damage it takes (1 = normal, 0 = immune, 2 = double).
- `static readonly SkillShot -> GateField<double>` — The share of skill-shot damage it takes (1 = normal, 0 = immune, 2 = double).
- `static readonly Stone -> GateField<double>` — The share of stone damage it takes (1 = normal, 0 = immune, 2 = double).
- `static readonly Wood -> GateField<double>` — The share of wood damage it takes (1 = normal, 0 = immune, 2 = double).

## FrameState `1.0.0` — Per-frame values of live entities through the Gate: `frame[e:4711].transform.scale.x`, `frame[e:4711].ai.target`.
- `const Name = "frame" -> string` — The kind's name: `frame`.
- `static readonly ProgramSlots -> GateField<string>` — The declared Kiln programs' write slots (`frame[world].programSlots`, JSON): program, mod, who, writes, updates.
- `static Teleport(GateKey entity, Vector3 to, double? faceYaw = null, bool findGround = true, bool checkpoint = false) -> GateAction` — Moves an entity through the game's own teleport (an action: pending until it moved; its receipt has the position...
- `static TeleportToSpawnPoint(GateKey entity, EntityId spawnPoint, bool checkpoint = false) -> GateAction` — Lands an entity on a spawn point's pads (an altar, a spire) through the game's own teleport.
- `static World { get; } -> GateKey` — The key of the world-wide frame fields (`FrameState.ProgramSlots`).

## FrameState.Ai `1.0.0` — A creature's AI target.
- `static readonly Target -> GateField<EntityId>` — The creature the AI fights now (`EntityId.None`: none).

## FrameState.Transform `1.0.0` — CurrentTransform's fields.

## FrameState.Transform.Position `1.0.0` — The position in metres (read; a write is refused `gate:unproven`: use `FrameState.Teleport`).
- `static readonly X -> GateField<double>` — X in metres.
- `static readonly Y -> GateField<double>` — Y (up) in metres.
- `static readonly Z -> GateField<double>` — Z in metres.

## FrameState.Transform.Scale `1.0.0` — The scale factors (writes and holds).
- `static readonly X -> GateField<double>` — The scale along X.
- `static readonly Y -> GateField<double>` — The scale along Y (up).
- `static readonly Z -> GateField<double>` — The scale along Z.

## Gate `1.0.0` — The Gate: every game value a mod reads or changes, by registry field and key.
- `static Act(GateAction action) -> GateTicket` — An action at the Gate's next turn: a call into the game's own code (give, take, damage, spawn, teleport, ...).
- `static Begin() -> GateTransaction` — Several writes in one turn, all or nothing.
- `static CanHoldInStep<T>(GateField<T> field, GateKey key) -> bool` — Whether a hold of this field can apply inside the game's own step (`GateCadence.Inline`), so the game never reads...
- `static DeclareInPlace(string reference) -> GateDeclaration` — Says once that the calling mod's own code writes a field inside the game's own step (a hook of its own, a native...
- `static DeclareInPlace<T>(GateField<T> field) -> GateDeclaration` — `Gate.DeclareInPlace` for one field of every key: the calling mod's own code writes it inside the game's step...
- `static Frame(WorldKind world = WorldKind.Server) -> GateFrame` — A read lease on one world's live per-frame state (positions, velocities, poses), with no copies.
- `static Hold<T>(GateField<T> field, GateKey key, GateHoldKind kind, T value, T? max = default(T?), GateRemoval removal = GateRemoval.Default, GateCadence cadence = GateCadence.Default) -> GateHold` — Holds one field of one key: `GateHoldKind.Pin` at `value`, `GateHoldKind.Min` or `GateHoldKind.Max` at it, or...
- `static HoldRange<T>(GateField<T> field, GateKey key, T min, T max, GateRemoval removal = GateRemoval.Default, GateCadence cadence = GateCadence.Default) -> GateHold` — Holds one number of one key between `min` and `max`, both included: a `GateHoldKind.Range` hold as `Gate.Hold` makes...
- `static Journal<T>(GateField<T> field, GateKey key) -> string` — One field's journal for one key (its value before the first mod's write, Kiln's last value, the mods that wrote or...
- `static Read<T>(GateField<T> field, GateKey key) -> T` — A field's value for one key, as mods see it (every mod's writes and holds included).
- `static ReadJson(string reference) -> string` — Any field by its ref (`inventoryState[h:...].slots`), as JSON: lists, ids and enums by name.
- `static Report() -> GateReport` — The Gate's report (owners, holds, journals, refusals, the turn's cost) as JSON.
- `static Write<T>(GateField<T> field, GateKey key, T value, GateOp op = GateOp.Set, GateRemoval removal = GateRemoval.Default, string? source = null) -> GateTicket` — One write of one field, at the Gate's next turn of the field's world, owned by the calling mod.

## GateAction `1.0.0` — An action: a call into the game's own code (give, take, damage, spawn, teleport, ...) at the Gate's next turn, recorded with the mod that asked.
- `GateAction(string Ref, string Arguments)`
- `Arguments { get; init; } -> string` — Its arguments as one JSON object (`{"amount":25}`; `GateArgs` builds it).
- `Ref { get; init; } -> string` — The action's field with its key: `inventoryState[h:...].give`.

## GateActionArg `1.0.0` — One argument of an action, as its registry declares it.
- `GateActionArg(string Name, GateArgType Type, bool Required, double? Min, double? Max, IReadOnlyList<string> Values, string Doc)`
- `Doc { get; init; } -> string` — What the argument does, in its registry's words.
- `Max { get; init; } -> double?` — The largest number it takes; null for no upper bound.
- `Min { get; init; } -> double?` — The smallest number it takes; null for no lower bound.
- `Name { get; init; } -> string` — The argument's name in the arguments object (`amount`).
- `Required { get; init; } -> bool` — The call is refused without it.
- `Type { get; init; } -> GateArgType` — What the argument holds.
- `Values { get; init; } -> IReadOnlyList<string>` — The values an `GateArgType.Enum` argument takes; empty for other types.

## GateActionInfo `1.0.0` — One action of the catalog: `creatureState.damage`, its key, its arguments and its receipt's fields.
- `GateActionInfo(string Name, string Registry, string Action, GateKeyKind Key, bool ClientOwned, bool Pending, string Receipt, IReadOnlyList<GateActionArg> Arguments, string Doc)`
- `Action { get; init; } -> string` — The action's name within its registry (`damage`).
- `Arguments { get; init; } -> IReadOnlyList<GateActionArg>` — The arguments it takes.
- `ClientOwned { get; init; } -> bool` — The action runs on the client's side, not the server's.
- `Doc { get; init; } -> string` — What the action does, in its registry's words.
- `Key { get; init; } -> GateKeyKind` — The kind of key a call names (an entity, a character, an inventory's holder, the world, ...).
- `Name { get; init; } -> string` — The action's catalog name, registry and action: `creatureState.damage`.
- `Pending { get; init; } -> bool` — The game finishes it in a later step: a call's result is `GateOutcome.Pending` first, then the answer.
- `Proven { get; } -> bool` — A call can run on this build (`GateActionInfo.State` is `proven`).
- `Reason { get; init; } -> string?` — Why a call is refused on this build; null for a proven action.
- `Receipt { get; init; } -> string` — The receipt's fields as a JSON object (`{"entity": "key"}`); empty when it gives no receipt.
- `RefOf(GateKey key) -> string` — The action's ref for one key: `creatureState[e:4711.3].damage`.
- `Registry { get; init; } -> string` — The registry it belongs to (`creatureState`).
- `State { get; init; } -> string` — The action's state on this game build: `proven`, or `unmapped` / `unproven` / `removed` (a call is refused with...

## GateActionResult `1.0.0` — An action's outcome with its receipt: what the game did (`{"entity": "e:9120.1"}`, `{"given": 5}`).
- `GateActionResult(GateResult Result, string? Receipt)`
- `Get(string name) -> string?` — One member of the receipt as text (a string's value, a number or true/false as written); null when absent.
- `Ok { get; } -> bool` — The action was applied.
- `Reason { get; } -> string?` — Why the action did not succeed (a stable `gate:` token first), or null on success.
- `Receipt { get; init; } -> string?` — The receipt as JSON, or null when none is available.
- `Result { get; init; } -> GateResult` — The call's outcome, as for a write.

## GateActions `1.0.0` — The Gate's actions: build, ask, look up, and read their receipts and records.
- `static Act(string registry, GateKey key, string action, GateArgs? args = null) -> GateTicket` — Asks an action at the Gate's next turn (`Gate.Act`).
- `static Catalog() -> IReadOnlyList<GateActionInfo>` — Every action Kiln's binders offer now (empty in a Kiln without the framework).
- `static Find(string name) -> GateActionInfo?` — One action by its name (`creatureState.damage`); null when no binder offers it now.
- `static Of(string registry, GateKey key, string action, GateArgs? args = null) -> GateAction` — An action of a registry for one key with its arguments.
- `static Receipt(GateTicket ticket) -> string?` — An action's receipt as JSON, or null when none is available.
- `static Records() -> string` — The action records as JSON: per (action, mod) calls, refusals and old APIs' noted calls, and the recent calls (who...
- `static ResultWithReceipt(this GateTicket ticket) -> Task<GateActionResult>` — The action's outcome after its turn, with its receipt.

## GateArgs `1.0.0` — An action's arguments, built as the one JSON object the Gate takes (invariant numbers, escaped strings).
- `Set(string name, GateKey key) -> GateArgs` — A key argument (`e:4711.3`).
- `Set(string name, bool value) -> GateArgs` — A true/false argument.
- `Set(string name, double value) -> GateArgs` — A number argument.
- `Set(string name, double x, double y, double z) -> GateArgs` — A position argument (`[x, y, z]`).
- `Set(string name, int value) -> GateArgs` — A whole-number argument.
- `Set(string name, long value) -> GateArgs` — A whole-number argument.
- `Set(string name, string? value) -> GateArgs` — A string, Kiln id or enum argument; null leaves it out.
- `SetJson(string name, string json) -> GateArgs` — A JSON argument as its text (`GateArgType.Json`).

## GateArgType `1.0.0` — What one argument of an action holds (kiln_gate_actions.h KILN_GATE_ARG_*).
enum: Number, Int, Bool, String, Id, Key, Vec3, Enum, Json

## GateCadence `1.0.0` — How often a hold is re-applied (kiln_gate.h KILN_GATE_CADENCE_*).
enum: Default, Step, Change, Inline

## GateDeclaration `1.0.0` — What became of `Gate.DeclareInPlace`.
- `GateDeclaration()`
- `GateDeclaration(bool Ok, string? Reason)`
- `Ok { get; init; } -> bool` — The Gate knows the calling mod's code writes the field.
- `Reason { get; init; } -> string?` — Why not (a stable `gate:` token first); null when `Ok`.

## `GateField<T>` `1.0.0` — One named value of a registry, typed: `CreatureState.Health` (generated by tools/registrygen for every instance registry), or one a mod makes for a registry it names.
- `GateField(string registry, string name, GateSpace space = GateSpace.Instance)` — A field of a registry: `new GateField<int>("creatureState", "health")`.
- `Name { get; } -> string` — The field's Kiln name (`attributes.stamina`).
- `RefOf(GateKey key) -> string` — The ref of this field for one key: `creatureState[e:4711.3].health`.
- `Registry { get; } -> string` — The registry (`creatureState`).
- `Space { get; } -> GateSpace` — Where its values live.

## GateFrame `1.0.0` — A read lease on a world's live state: component bytes straight from game memory, no copies, valid until disposed (before the callback that opened it ends).
- `Component(EntityId entity, uint componentHash) -> ReadOnlySpan<byte>` — One component of one entity, as its bytes in game memory (empty: the entity has none, or the budget refused).
- `Dispose() -> void` — Ends the lease.
- `Read<T>(EntityId entity, uint componentHash) -> T` — One component as its struct (Kiln.Game's generated layout), by reference into game memory: no copy.
- `ReadsLeft { get; } -> uint` — The mod's frame-read budget left in this step.
- `Step { get; } -> ulong` — The step the lease reads.

## GateHold `1.0.0` — A hold on one field of one key: the Gate re-applies it at the field's cadence until it is released (or its mod goes, with its `GateRemoval` choice).
- `Active { get; } -> bool` — True while the Gate holds the field, as `GateHold.Ok`: false for a refused hold, after `GateHold.Release`, and once...
- `Dispose() -> void` — Release with the hold's own removal choice.
- `Field { get; } -> string` — The field as `registry.name` (`creatureState.health`), as asked: readable from a refused and from an ended hold too...
- `Key { get; } -> GateKey` — Whose value of the field.
- `Kind { get; } -> GateHoldKind` — Pin, min, max or range.
- `Max { get; } -> GateValue` — The upper end of a `GateHoldKind.Range`; no value for the other kinds.
- `Ok { get; } -> bool` — True while the Gate holds the field for this hold: false once it was released, and once the Gate dropped it (a newer...
- `Reason { get; } -> string?` — Why the hold was refused, or that the Gate dropped it since; null while it holds and after your own `GateHold.Release`.
- `Release(GateRemoval removal = GateRemoval.Default) -> bool` — Ends the hold, from any mod's code: it stays the hold of the mod that made it.
- `Ticket { get; } -> GateTicket` — The hold's first application (its result says whether the field took it).
- `Value { get; } -> GateValue` — The value asked for: what a pin holds, the floor of a min, the ceiling of a max, the low end of a range.

## GateHoldKind `1.0.0` — A hold's kind (kiln_gate.h KILN_GATE_PIN ..).
enum: Pin, Min, Max, Range

## GateKey `1.0.0` — Which thing of a registry a value belongs to: one creature, one character, one item, the world, a definitions entry.
- `A { get; } -> ulong` — The key's first number (its meaning is the kind's: an entity id, an account, a record id).
- `B { get; } -> ulong` — The key's second number (an entity's generation or its ref's serial, a character id).
- `static Character(ulong account, Guid character) -> GateKey` — A character by its account and its character id (a GUID), as Kiln.Saves' character key names it: the key's words are...
- `static Character(ulong account, ulong character) -> GateKey` — A character by the key's two words as kiln_gate.h has them: the halves of the character id (a GUID; see...
- `Equals(GateKey other) -> bool`
- `static Holder(EntityId holder) -> GateKey` — A holder of inventories by its entity (`inventoryState[h:4711]`): a player, a chest, a villager.
- `static Id(string kilnId) -> GateKey` — A definitions entry by its Kiln id (`game:material_t1_wood_logs`, `<mod>:<name>`).
- `static ItemRecord(ulong record) -> GateKey` — An item instance by its saved instance record id (Kiln.Saves' InstanceData record, the 16 hex digits of...
- `Kind { get; } -> GateKeyKind` — What the key names.
- `static Of(EntityId entity) -> GateKey` — A live entity by its id (any generation: the one alive now).
- `static Of(EntityRef entity) -> GateKey` — A live entity by its id and serial: the ref's whole `EntityRef.Serial` is the key's `GateKey.B`...
- `static Of(ItemInstanceRef item) -> GateKey` — One item in the world by its entity and serial.
- `static operator !=(GateKey left, GateKey right) -> bool`
- `static operator ==(GateKey left, GateKey right) -> bool`
- `static Pet(ulong record) -> GateKey` — A pet by its record id.
- `Text { get; } -> string?` — The Kiln id of a definitions key (`GateKeyKind.Id`), or the text of a key Kiln resolves itself.
- `static World { get; } -> GateKey` — The running world.

## GateKeyKind `1.0.0` — The kind of thing a key names (kiln_gate.h KILN_GATE_KEY_*).
enum: None, Entity, Character, Item, Holder, World, Pet, Id, Event, Raw, Asset

## GateOp `1.0.0` — A relative or absolute write (kiln_gate.h KILN_GATE_OP_*).
enum: Set, Add, Mul

## GateOutcome `1.0.0` — What became of a write (kiln_gate.h KILN_GATE_QUEUED ..).
enum: Queued, Applied, Clamped, Refused, Dropped, Pending, Uncertain

## GateRaw `1.0.0` — The Advanced tier (the Native tier, docs/kiln/modding/tiers.md): game memory by game path, symbol or address, owned, journaled and reverted like every Gate write.
- `static Patch(GateRawRef place, ReadOnlySpan<byte> bytes) -> GateTicket` — Patches code at the place now (restored when the mod goes).
- `static Read(GateRawRef place, Span<byte> into) -> bool` — Reads `into`.Length bytes at the place (SEH-guarded; never journaled).
- `static Write(GateRawRef place, ReadOnlySpan<byte> bytes, GateRemoval removal = GateRemoval.Default) -> GateTicket` — Writes the bytes at the place at the Gate's next turn (reverted when the mod goes, unless kept).

## GateRawRef `1.0.0` — A place of the raw tier (Advanced, the Native tier): `sym:<name>+0x18:4`, `addr:0x7ff6...:4`, or `game:<view>/<id>/<member path>`.
- `GateRawRef()`
- `GateRawRef(string Text)`
- `Text { get; init; } -> string` — The place as text, without `raw[...]`: `sym:<name>+0x18:4`.

## GateRemoval `1.0.0` — What happens to a write or a hold when its mod goes (unloaded, disabled, removed).
enum: Default, Revert, Keep

## GateReport `1.0.0` — The Gate's report: owners, holds, journals, refusals and the turn's cost, as JSON (registry.json's Gate sections are made from it).
- `GateReport(string Json)`
- `Json { get; init; } -> string` — The report as JSON; `{}` when the Gate is not available.

## GateResult `1.0.0` — What became of one write, hold or transaction.
- `GateResult(GateOutcome Outcome, ulong Ticket, ulong Step, GateValue Before, GateValue After, string Reason)`
- `After { get; init; } -> GateValue` — The field's value after the turn.
- `Before { get; init; } -> GateValue` — The field's value before the turn.
- `InPlace { get; init; } -> bool` — Another mod declared (`Gate.DeclareInPlace`) that its own code writes this field inside the game's step, so the...
- `Ok { get; } -> bool` — Applied (as asked, or clamped by a hold).
- `Outcome { get; init; } -> GateOutcome` — What happened to it.
- `Reason { get; init; } -> string` — Why, starting with a stable `gate:` token; empty when applied as asked.
- `SameTurn { get; init; } -> bool` — Another mod wrote the same field in the same turn (both applied, in order; the report names both).
- `Step { get; init; } -> ulong` — The world step it was applied in; 0 while queued or when it was refused at once.
- `Ticket { get; init; } -> ulong` — The ticket it was queued under.

## GateSpace `1.0.0` — Where a field's values live (kiln_gate.h KILN_GATE_SPACE_*).
enum: Definitions, Instance, Frame, Event, Raw, Asset, Declared

## GateTicket `1.0.0` — A write's receipt: refused at once (`GateTicket.Ok` false, `GateTicket.Reason`), or queued for the Gate's next turn, whose outcome `GateTicket.Result` gives.
- `Ok { get; } -> bool` — True when the write was queued.
- `Poll() -> GateResult` — The outcome so far, without waiting (`GateOutcome.Queued` until its turn).
- `Reason { get; } -> string?` — Why the write was refused at once (a stable `gate:` token first); null when it was queued.
- `Result { get; } -> Task<GateResult>` — The write's outcome, after the Gate's turn that applied it (in the world's Pre).
- `Ticket { get; } -> ulong` — The ticket (never 0 when queued).

## GateTransaction `1.0.0` — Several writes in one turn, all or nothing (a refusal of one refuses all).
- `Commit() -> GateTicket` — Queues every write of the transaction for one turn; the ticket's result is the whole transaction's.
- `Dispose() -> void` — Aborts the writes not committed.
- `Reason { get; } -> string?` — Why the transaction could not begin; null when it did.
- `Write<T>(GateField<T> field, GateKey key, T value, GateOp op = GateOp.Set, GateRemoval removal = GateRemoval.Default, string? source = null) -> GateTicket` — One write of the transaction (its own ticket; the whole transaction's is `GateTransaction.Commit`'s).

## GateValue `1.0.0` — A value as the Gate reports it (a write's value before and after its turn).
- `GateValue()`
- `GateValue(GateValueType Type, long Integer, double Number)`
- `Integer { get; init; } -> long` — The value as a whole number, for `GateValueType.Bool` (0 or 1) and `GateValueType.Int`.
- `Number { get; init; } -> double` — The value as a number, for `GateValueType.Float` and `GateValueType.Time`.
- `Type { get; init; } -> GateValueType` — The value's type: which of `Integer` and `Number` holds it.

## GateValueType `1.0.0` — A `GateValue`'s type (kiln_content.h KILN_CV_*).
enum: None, Bool, Int, Float, Time, Guid

## InventoryState `1.0.0` — One holder's inventories (a player, a chest, a villager): a read view of its slots, and the game's own inventory actions (give, take, move, equip, unequip, rename)...
- `static Equip(GateKey key, long slot, long? equipmentSlot = null) -> GateAction` — Puts on an item a player has, through the game's own equip (the holder is the player).
- `static Give(GateKey key, string item, long? count = null, long? level = null, long? rarity = null, long? slot = null, bool? allOrNothing = null, bool? notify = null) -> GateAction` — Puts items into the holder's inventories through the game's own inventory transaction (stacks topped up first, gear...
- `static Move(GateKey key, long from, long to, long? toSlot = null, long? count = null, string? item = null, bool? actionBar = null, bool? equipped = null) -> GateAction` — Moves a stack from one of the holder's slots into another holder (or one of its slots), keeping the item's own...
- `const Name = "inventoryState" -> string` — The registry's name: `inventoryState`.
- `static Rename(GateKey key, string text) -> GateAction` — Names a container the way a player's Rename button does (an empty text clears the name).
- `static readonly Slots -> GateField<string>` — Every stack: {slot (flat, as the save numbers it), item (the item id), count, itemState (ie:\<entity>.\<stamp> of...
- `static Take(GateKey key, string item, long? count = null, long? slot = null) -> GateAction` — Takes items out of the holder's inventories through the game's own transaction (all or nothing).
- `static Unequip(GateKey key, long equipmentSlot) -> GateAction` — Takes off what an equipment slot of the player holds (it needs a free slot).

## ItemState `1.0.0` — One item entity's live values (a piece of gear, a tool, a water container): its durability, level, rarity and enhancements, Kiln's power and armour scales, and its fuel.
- `static readonly ArmourScale -> GateField<double>` — x the armour the item adds to its wearer (1 = its own).
- `static readonly Durability -> GateField<int>` — Current durability.
- `static readonly DurabilityMax -> GateField<int>` — Max durability, current kept at the same share of it.
- `static readonly Dye -> GateField<int>` — The dye's item id (0: undyed).
- `static readonly Enhancements -> GateField<int>` — Unlocked enhancements (perks), 0 .. rarity + 1; the level moves with them as the game's own upgrade does.
- `static readonly Equipped -> GateField<bool>` — Worn or held.
- `static readonly Fuel -> GateField<int>` — Water in a container (units, 64 per charge).
- `static readonly FuelMax -> GateField<int>` — The container's capacity.
- `static readonly Gem -> GateField<int>` — The socketed gem's item id (0: an empty gem slot; absent without one).
- `static readonly GemLevel -> GateField<int>` — The socketed gem's level.
- `static readonly Level -> GateField<int>` — The shown level (enhancements included); its base must be in the item type's level range.
- `const Name = "itemState" -> string` — The registry's name: `itemState`.
- `static readonly PowerScale -> GateField<double>` — x the damage the item's impacts deal (1 = its own power), applied where the game computes it; nothing of the item's...
- `static readonly Rarity -> GateField<int>` — 0 Common ..

## LocalAudio `1.0.0` — Sounds this client plays (kiln.audio: cues in a scene, voice-over lines, narration).
- `static readonly Live -> GateField<int>` — Kiln's sounds pending or playing.
- `const Name = "localAudio" -> string` — The registry's name: `localAudio`.
- `static Narrate(GateKey key) -> GateAction` — Narrates a voice-over line for the calling mod through the lore queue (kiln.audio narrate, as Kiln.Audio's...
- `static NarrateVoiceover(GateKey key, string line, long? nameLoca = null, long? descriptionLoca = null) -> GateAction` — Narrates a voice-over line for the calling mod through the lore queue (kiln.audio narrate, as Kiln.Audio's...
- `static Play(GateKey key, string cue, long? scene = null, Vector3? at = null, long? follow = null, double? volume = null, long? fadeInMs = null) -> GateAction` — Plays a cue for the calling mod (kiln.audio play): 2D, at a place, or following an entity.
- `static PlayVoiceover(GateKey key, string line, long? speaker = null, Vector3? at = null) -> GateAction` — Speaks a voice-over line for the calling mod on the game's dialogue channel (kiln.audio voiceover_play, as...
- `static Stop(GateKey key, long? sound = null, long? fadeMs = null) -> GateAction` — Stops one sound of the calling mod (sound), or every sound and line it started (no sound).
- `static Voiceover(GateKey key) -> GateAction` — Speaks a voice-over line for the calling mod on the game's dialogue channel (kiln.audio voiceover_play, as...
- `static readonly VoiceVolume -> GateField<double>` — The voice-over volume the game's manager applies.

## LocalCamera `1.0.0` — The local player's camera as this client drew it (kiln.camera's rendered snapshot) and its render-only leases (kiln.camera's LOCAL_VISUAL endpoint: a lens, a shake...
- `static Apply(GateKey key, long durationMs, double? fov = null, double? shakeAmplitude = null, double? shakeFrequency = null, long? shakeFalloffMs = null, long? priority = null, long? blendInMs = null, long? blendOutMs = null) -> GateAction` — A render-only camera lease of the calling mod for the local player (a lens, a shake or both), as Kiln.Camera's...
- `static Clip(GateKey key, double near, double far, long durationMs, double? fov = null, long? priority = null) -> GateAction` — Sets both clip planes on the local camera for one lease.
- `static End(GateKey key, long lease) -> GateAction` — Ends a camera lease of the calling mod.
- `static readonly Far -> GateField<double>` — Far clip distance of the most recent rendered frame, in metres.
- `static readonly Fov -> GateField<double>` — The vertical field of view the newest frame was drawn with, degrees.
- `static readonly Leases -> GateField<int>` — kiln.camera's live leases of every endpoint in this process.
- `static Level(GateKey key, long durationMs, double? cutAbove = null, double? cutPointX = null, double? cutPointZ = null, double? cutRiseX = null, double? cutRiseZ = null, double? detailX = null, double? detailY = null, double? detailZ = null, double? detailRadius = null, double? near = null, double? far = null, double? fov = null, long? priority = null) -> GateAction` — Cut the local view along a horizontal or sloping plane, move terrain detail or do both.
- `const Name = "localCamera" -> string` — The registry's name: `localCamera`.
- `static readonly Near -> GateField<double>` — Near clip distance of the most recent rendered frame, in metres.

## LocalCamera.Position `1.0.0` — The `position` fields.
- `static readonly X -> GateField<double>` — Where the newest frame was drawn from: x, world metres.
- `static readonly Y -> GateField<double>` — Where the newest frame was drawn from: y (up), world metres.
- `static readonly Z -> GateField<double>` — Where the newest frame was drawn from: z, world metres.

## LocalMap `1.0.0` — The game's world map as this client draws it (kiln.map: read in each UI frame; mods' right-click entries are Kiln.Map's).
- `const Name = "localMap" -> string` — The registry's name: `localMap`.
- `static readonly Open -> GateField<bool>` — The map was drawn in the last completed UI frame.
- `static readonly Screen -> GateField<int>` — The HUD screen of that frame (4 the in-game menu's map tab, 5 the M map; 0 closed).
- `static readonly Zoom -> GateField<double>` — UI units per metre (the game's zoom).

## LocalMap.Cursor `1.0.0` — The `cursor` fields.
- `static readonly X -> GateField<double>` — Where the cursor points on the map: x, world metres (0 when it is off the map).
- `static readonly Z -> GateField<double>` — Where the cursor points on the map: z, world metres.

## LocalMarkers `1.0.0` — Markers this client shows (kiln.markers' local store: world markers, compass and map icons of its mods).
- `static Clear(GateKey key) -> GateAction` — Removes every local marker of the calling mod.
- `static readonly Count -> GateField<int>` — Local marker records of every mod.
- `const Name = "localMarkers" -> string` — The registry's name: `localMarkers`.
- `static Remove(GateKey key, string keyArgument) -> GateAction` — Removes a local marker of the calling mod by its key.
- `static Set(GateKey key) -> GateAction` — Sets a local marker of the calling mod (kiln.markers set_local, as Kiln.Markers' Markers.Set; marker JSON's names...
- `static SetMarker(GateKey key, string keyArgument, Vector3 position, string text, string? icon = null, long? surfaces = null, double? height = null, double? maxDistance = null, long? priority = null, long? rgba = null, string? mapLabel = null, string? textStyle = null, bool? showIcon = null, bool? showDistance = null, double? bar = null, string? shape = null) -> GateAction` — Sets a local marker of the calling mod (kiln.markers set_local, as Kiln.Markers' Markers.Set; marker JSON's names...

## LocalPlayer `1.0.0` — This client's local player as the client sees it (kiln.client: the local player's entity and session, its crosshair trace) and the input Kiln sends through its own...
- `static Build(GateKey key, string action, long? item = null, long? material = null, long? slot = null, Vector3? position = null, string? rotation = null, Vector3? scale = null, long? target = null) -> GateAction` — One building action through the local player's own input (kiln.client building input); the server still checks it as...
- `static readonly Entity -> GateField<int>` — The local player's entity in the client world (0: none).
- `static Input(GateKey key) -> GateAction` — Plays one step of game input for the calling mod through Kiln's own input path (kiln.client.game_input plays, as...
- `const Name = "localPlayer" -> string` — The registry's name: `localPlayer`.
- `static PlayInput(GateKey key, string step, string? action = null, long? samples = null, double? directionX = null, double? directionY = null, long? slot = null, bool? relative = null, bool? whileUnfocused = null) -> GateAction` — Plays one step of game input for the calling mod through Kiln's own input path (kiln.client.game_input plays, as...
- `static readonly Session -> GateField<int>` — The client world's session (each joined or hosted game is one).

## LocalPlayer.Crosshair `1.0.0` — The `crosshair` fields.
- `static readonly Distance -> GateField<double>` — Metres from the trace's start to the hit.
- `static readonly Entity -> GateField<int>` — The hit entity (0: terrain or nothing).
- `static readonly Hit -> GateField<bool>` — The game's crosshair trace hit something within its reach (a fresh sample).
- `static readonly X -> GateField<double>` — The hit point: x, world metres.
- `static readonly Y -> GateField<double>` — The hit point: y (up), world metres.
- `static readonly Z -> GateField<double>` — The hit point: z, world metres.

## LocalRender `1.0.0` — What Kiln draws over or into this client's frames (kiln.ui: outlines of entities in the game's own highlight, the overlay, the graphics tools and the upscaler behind...
- `static ClearLightReach(GateKey key) -> GateAction` — Releases the calling mod's hold on far lights.
- `static ClearOutlines(GateKey key) -> GateAction` — Removes every outline of the calling mod.
- `static GameUi(GateKey key) -> GateAction` — Kiln's own lines in the game's menus and popups (the menu footer, the Kiln page, popups), recorded once each under...
- `const Name = "localRender" -> string` — The registry's name: `localRender`.
- `static Outline(GateKey key, long entity, long rgba, long? priority = null, long? durationMs = null) -> GateAction` — Outlines an entity for the calling mod in the game's own highlight (kiln_render.h outline).
- `static readonly Outlines -> GateField<int>` — Entity outlines of every mod drawn now.
- `static readonly OverlayOpen -> GateField<bool>` — Kiln's overlay has the input (its menu or a window takes the mouse).
- `static SetLightReach(GateKey key, double min, double max) -> GateAction` — Holds the far lights' draw distances on this client.

## LocalRender.Lights `1.0.0` — The `lights` fields.

## LocalRender.Lights.Reach `1.0.0` — The `reach` fields.
- `static readonly Max -> GateField<double>` — Distance where the far lights disappear on this client, in metres.
- `static readonly Min -> GateField<double>` — Distance where the far lights start fading on this client, in metres.

## LocalRender.Views `1.0.0` — The `views` fields.
- `static readonly Actors -> GateField<int>` — Posed groups in the last drawings of live second views on this client.
- `static readonly Live -> GateField<int>` — Of these, the ones whose pictures arrive.
- `static readonly Objects -> GateField<int>` — Objects shown in the last drawings of live second views on this client.
- `static readonly Open -> GateField<int>` — Second views of the world the mods on this client hold now, hidden and waiting ones too.
- `static readonly Requested -> GateField<int>` — Second views of the world this start of the game made room for: limits.sceneViews as it was before the game's own...
- `static readonly Room -> GateField<int>` — Second views of the world that can be there at the same time now: 0 without a request, without a world and wherever...

## LocalScreen `1.0.0` — Full-screen effects on this client's picture (kiln.screen: exposure, contrast, saturation, tint, vignette, a fill colour).
- `const Name = "localScreen" -> string` — The registry's name: `localScreen`.
- `static Play(GateKey key, double? strength = null, double? fadeIn = null, double? seconds = null, double? fadeOut = null, double? exposure = null, double? contrast = null, double? saturation = null, double? gamma = null, double? temperature = null, string? tint = null, string? vignette = null, double? vignetteRadius = null, double? vignetteSoftness = null, string? fill = null, long? order = null) -> GateAction` — Plays an effect of the calling mod (kiln_screen.h's KilnScreenEffect; what is left out is "no change").
- `static readonly Playing -> GateField<int>` — Effects playing now (fading out counts).
- `static readonly Ready -> GateField<bool>` — The pass exists: the next frame with an effect draws it.
- `static Stop(GateKey key, long? handle = null, bool? immediate = null) -> GateAction` — Stops one effect of the calling mod (handle), or all of them (no handle).

## LocalSurfaces `1.0.0` — The terrain surface tables as kiln.surfaces cooked them for this process's world tables (a view).
- `const Name = "localSurfaces" -> string` — The registry's name: `localSurfaces`.
- `static readonly State -> GateField<int>` — kiln.surfaces' state.

## LocalTexts `1.0.0` — The game's own texts on a game client, per language and with the game's markup: a read-only view of its text tables.
- `static readonly Count -> GateField<int>` — The rows of all the language's pages together; a repeated tag counts once per row.
- `static readonly Languages -> GateField<string>` — The languages the game ships ("en-us", "de-de", ...), in the game's order; the same under every key.
- `const Name = "localTexts" -> string` — The registry's name: `localTexts`.
- `static readonly Pages -> GateField<int>` — The pages of the language's table: texts reads page 0 .. pages - 1.
- `static readonly Shipped -> GateField<bool>` — The game ships the key's language, also while its texts cannot be read yet.
- `static readonly Texts -> GateField<string>` — The key's page of the table: whole rows in the table's order, at most 60 KiB of JSON.

## LocalUi `1.0.0` — The game's own UI on this client as Kiln's mods change it (kiln.ui.values and its siblings: item detail values and lines, slot tints and bars, the native chest row...
- `static CloseDetails(GateKey key) -> GateAction` — Closes Kiln's tooltip details window (kiln.ui.values close_tooltip_details).
- `static readonly DetailsOpen -> GateField<bool>` — Kiln's tooltip details window is open.
- `static GemForge(GateKey key) -> GateAction` — Sets the item categories the calling mod lets the Gem Forge socket, as Kiln.Abilities' Gems.AllowSockets does...
- `const Name = "localUi" -> string` — The registry's name: `localUi`.
- `static Provider(GateKey key) -> GateAction` — Removes one of the calling mod's live UI providers by its UiValueRegistration.Handle, as disposing that registration...
- `static readonly Providers -> GateField<int>` — Live providers of mods (values, scales, lines, tints, chest buttons, slot and change observers).
- `static RemoveProvider(GateKey key, string handle) -> GateAction` — Removes one of the calling mod's live UI providers by its UiValueRegistration.Handle, as disposing that registration...
- `static SetGemForgeSockets(GateKey key, long categories) -> GateAction` — Sets the item categories the calling mod lets the Gem Forge socket, as Kiln.Abilities' Gems.AllowSockets does...

## PersonalPins `1.0.0` — The current player's own map pins (kiln.pins: the pins the game saves with the character, not kiln.markers' session markers).
- `static readonly Count -> GateField<int>` — Pins in kiln.pins' copy of the current character's pins (the last client step's); unavailable while it has none: a...
- `const Name = "personalPins" -> string` — The registry's name: `personalPins`.
- `static Remove(GateKey key, string id) -> GateAction` — Queues the removal of one of the player's pins by its Kiln pin id, through kiln.pins' own remove...

## PetState `1.0.0` — One pet's live state (Kiln.Pets' roster record) and one tame attempt's (Kiln.Taming), on the server: what Kiln.Pets and Kiln.Taming publish, read through the Gate...
- `static Command(GateKey key, string? request = null) -> GateAction` — Gives it an order (Pets.Command): follow, stay or attack a target.
- `static Dismiss(GateKey key, string? request = null) -> GateAction` — Sends it away (Pets.Dismiss).
- `static readonly Downed -> GateField<bool>` — It is down (its body was retired at a lethal hit; a revive brings it back).
- `static readonly Health -> GateField<int>` — Its health (0 while down; with no body, its kept share of healthMax).
- `static readonly HealthMax -> GateField<int>` — Its maximum health (the last body's).
- `static readonly Level -> GateField<int>` — Its level, 1 to 255.
- `const Name = "petState" -> string` — The registry's name: `petState`.
- `static readonly Order -> GateField<string>` — The order its owner gave: follow, stay or attack.
- `static Release(GateKey key, string? request = null) -> GateAction` — Releases it for good (Pets.Release).
- `static Revive(GateKey key, string? request = null) -> GateAction` — Revives a downed pet (Pets.Revive; its cost is paid from the owner's first slot that holds the whole of it).
- `static Summon(GateKey key, string? request = null) -> GateAction` — Brings it out next to its owner (Pets.Summon).
- `static readonly Summoned -> GateField<bool>` — Its owner wants it out (Pets.Summon sets it, Pets.Dismiss clears it; kept across logout).

## PetState.Taming `1.0.0` — The `taming` fields.
- `static readonly HeldRefunds -> GateField<string>` — The refunds Kiln.Taming holds for owners who were away when an attempt ended (TamingDefinition.HoldRefunds), one...
- `static readonly Progress -> GateField<int>` — The attempt's steps done.
- `static readonly Steps -> GateField<int>` — The steps the attempt needs.

## PlayerAnimation `1.0.0` — The player animation graph as kiln.playeranim merged mods' states into it on this process (a view; the states themselves are assets, lane G12).
- `const Name = "playerAnimation" -> string` — The registry's name: `playerAnimation`.
- `static readonly State -> GateField<int>` — kiln.playeranim's state (KILN_PA_*).
- `static readonly States -> GateField<int>` — Mods' animation states merged into the graph.

## PlayerCamera `1.0.0` — A player's camera as the server sets it (kiln.camera's SERVER_MODE: a stock camera mode for a time, reaching vanilla clients; REMOTE_VISUAL: a render-only lease sent...
- `static End(GateKey key, long lease) -> GateAction` — Ends a camera lease of the calling mod.
- `static readonly Leases -> GateField<int>` — kiln.camera's live leases of this player (stock mode and remote visual).
- `static Mode(GateKey key, long camera, long durationMs, long? priority = null, string? transition = null) -> GateAction` — Locks the player's stock camera mode for a time (Kiln.Camera's SetMode).
- `const Name = "playerCamera" -> string` — The registry's name: `playerCamera`.
- `static Visual(GateKey key, long durationMs, double? fov = null, double? shakeAmplitude = null, double? shakeFrequency = null, long? shakeFalloffMs = null, long? priority = null, long? blendInMs = null, long? blendOutMs = null) -> GateAction` — A render-only lease (a lens, a shake) sent to the player's Kiln client (Kiln.Camera's Send).

## PlayerKeys `1.0.0` — The Gate's keys of a player: the character a `playerState` value belongs to, and the player's inventories for `inventoryState`.
- `static Character(Guid characterId) -> GateKey` — The `playerState` key of a character (`playerState[c:..]`): its values follow the character, also after a restart...
- `static Inventory(EntityId holder) -> GateKey` — The `inventoryState` key of a holder: a player, a chest, a villager.
- `static Of(PlayerRef player) -> GateKey` — The `playerState` key of a player's character.

## PlayerMarkers `1.0.0` — Markers the server sends to one player (kiln.markers' server layers; e:0 is not a key: the broadcast layer is noted under the sender only).
- `static Clear(GateKey key) -> GateAction` — Takes back every marker the calling mod sent to the player.
- `const Name = "playerMarkers" -> string` — The registry's name: `playerMarkers`.
- `static Send(GateKey key) -> GateAction` — Sends a marker of the calling mod to the player (kiln.markers send, as Kiln.Markers' Markers.Send; marker JSON's...
- `static SendMarker(GateKey key, string keyArgument, Vector3 position, string text, string? icon = null, long? surfaces = null, double? height = null, double? maxDistance = null, long? priority = null, long? rgba = null, string? mapLabel = null, string? textStyle = null, bool? showIcon = null, bool? showDistance = null, double? bar = null, string? shape = null) -> GateAction` — Sends a marker of the calling mod to the player (kiln.markers send, as Kiln.Markers' Markers.Send; marker JSON's...
- `static readonly Sent -> GateField<int>` — Marker sends to this recipient that kiln.markers accepted in this session (every mod; a count Kiln keeps).
- `static Suppress(GateKey key, string keyArgument) -> GateAction` — Hides one of the calling mod's sent markers from the player without removing it (Kiln.Markers' SuppressSent); unsend...
- `static Unsend(GateKey key, string keyArgument) -> GateAction` — Takes a sent marker of the calling mod back by its key.

## WorldState `1.0.0` — The running server world's live values: the time of day and the clock's speed, the weather of each layer, the world settings and the Mother Flame's level.
- `static Build(GateKey key, string template, Vector3 position, double? yaw = null) -> GateAction` — Places a prop the way the game's building helper does (kiln.build): a template, or an item that places one, at a...
- `static Collect(GateKey key, GateKey station) -> GateAction` — A station's output collected into storage (kiln.stations collect).
- `static Craft(GateKey key, GateKey station, long recipe, long? count = null) -> GateAction` — A crafting order submitted at a station (kiln.stations submit: Stations.Craft), run by the game's own station.
- `static CraftSource(GateKey key, string op, long? handle = null) -> GateAction` — A crafting source a mod adds or removes (kiln.stations add_source/remove_source: extra storage the game's crafting...
- `static readonly DayLength -> GateField<double>` — Real seconds the day phase lasts now (write settings.dayTimeDuration to change it).
- `static Destroy(GateKey key, GateKey entity) -> GateAction` — Destroys a non-player entity (kiln.spawn; players' entities are refused) and drops its tracked record.
- `static readonly FlameLevel -> GateField<int>` — The Mother Flame's level (the world's progress).
- `static Inject(GateKey key, string request) -> GateAction` — A request event (a loot, an interaction) Kiln's program sends into the next step, seen like the game's own.
- `static readonly IsDay -> GateField<bool>` — True in the day phase, as of the last step.
- `const Name = "worldState" -> string` — The registry's name: `worldState`.
- `static readonly NightLength -> GateField<double>` — Real seconds the night phase lasts now (write settings.nightTimeDuration to change it).
- `static Offer(GateKey key, GateKey entity, string op, long component) -> GateAction` — An interaction offer component added to or removed from an entity (Gameplay.SpawnWithOffer, Offers).
- `static Spawn(GateKey key, string template, Vector3 position, double? yaw = null, long? level = null, string? tag = null) -> GateAction` — Spawns one entity of a template where the game creates it (kiln.spawn: the engine's own spawn), tracked with the...
- `static SpawnRule(GateKey key, string from, string to, double chance) -> GateAction` — A natural-spawn replacement rule of kiln.gameplay (Gameplay.ReplaceNaturalSpawns: a template the game's random...
- `static Terrain(GateKey key, string op, string shape, Vector3 center, Vector3 half, long? material = null, long? fromMaterial = null, double? levelY = null, double? strength = null, long? passes = null, bool? transient = null) -> GateAction` — A voxel shape edit through the engine's own writer (kiln.build shape: dig, add, flatten, smooth, paint, replace in a...
- `static readonly TimeOfDay -> GateField<double>` — The time of day in seconds after midnight, 0 to 86400 (the day/night clock moves it every step).
- `static readonly TimeScale -> GateField<double>` — The day/night clock's speed: 0 stops it, 1 is the game's normal speed, more runs it faster.
- `static Zone(GateKey key, string op, long? id = null, string? zone = null) -> GateAction` — A protection zone of kiln.gameplay (Gameplay.Zones: who may build, break, terraform or spawn where), a rule the mod...

## WorldState.Settings `1.0.0` — The `settings` fields.
- `static readonly AggroPoolAmount -> GateField<int>` — The world setting aggroPoolAmount (enshrouded_server.json gameSettings, group Enemies): read when enemies pick who...
- `static readonly BossDamageFactor -> GateField<double>` — The world setting bossDamageFactor (enshrouded_server.json gameSettings, group Enemies): applied every step.
- `static readonly BossHealthFactor -> GateField<double>` — The world setting bossHealthFactor (enshrouded_server.json gameSettings, group Enemies): boss max health, every step.
- `static readonly CurseModifier -> GateField<int>` — The world setting curseModifier (enshrouded_server.json gameSettings, group Enemies): the next curse roll.
- `static readonly DayTimeDuration -> GateField<double>` — The world setting dayTimeDuration (enshrouded_server.json gameSettings, group Time): the day/night clock takes it at...
- `static readonly EnableDurability -> GateField<bool>` — The world setting enableDurability (enshrouded_server.json gameSettings, group Survival): read on every durability loss.
- `static readonly EnableGliderTurbulences -> GateField<bool>` — The world setting enableGliderTurbulences (enshrouded_server.json gameSettings, group Survival): read by glider...
- `static readonly EnableStarvingDebuff -> GateField<bool>` — The world setting enableStarvingDebuff (enshrouded_server.json gameSettings, group Survival): read by the hunger update.
- `static readonly EnemyDamageFactor -> GateField<double>` — The world setting enemyDamageFactor (enshrouded_server.json gameSettings, group Enemies): applied every step.
- `static readonly EnemyHealthFactor -> GateField<double>` — The world setting enemyHealthFactor (enshrouded_server.json gameSettings, group Enemies): enemy max health, every step.
- `static readonly EnemyPerceptionRangeFactor -> GateField<double>` — The world setting enemyPerceptionRangeFactor (enshrouded_server.json gameSettings, group Enemies): read by target...
- `static readonly EnemyStaminaFactor -> GateField<double>` — The world setting enemyStaminaFactor (enshrouded_server.json gameSettings, group Enemies): read by the enemy programs.
- `static readonly ExperienceCombatFactor -> GateField<double>` — The world setting experienceCombatFactor (enshrouded_server.json gameSettings, group Rates): the next experience gain.
- `static readonly ExperienceExplorationQuestsFactor -> GateField<double>` — The world setting experienceExplorationQuestsFactor (enshrouded_server.json gameSettings, group Rates): the next...
- `static readonly ExperienceMiningFactor -> GateField<double>` — The world setting experienceMiningFactor (enshrouded_server.json gameSettings, group Rates): the next experience gain.
- `static readonly FactoryProductionSpeedFactor -> GateField<double>` — The world setting factoryProductionSpeedFactor (enshrouded_server.json gameSettings, group Rates): read by...
- `static readonly FishingDifficulty -> GateField<int>` — The world setting fishingDifficulty (enshrouded_server.json gameSettings, group Other), on game builds before...
- `static readonly FlameLevelFogRemoval -> GateField<int>` — The world setting flameLevelFogRemoval (enshrouded_server.json gameSettings, group World): read by the placement check.
- `static readonly FoodBuffDurationFactor -> GateField<double>` — The world setting foodBuffDurationFactor (enshrouded_server.json gameSettings, group Survival): the next food buff.
- `static readonly FromHungerToStarving -> GateField<double>` — The world setting fromHungerToStarving (enshrouded_server.json gameSettings, group Survival): read by the hunger update.
- `static readonly MiningDamageFactor -> GateField<double>` — The world setting miningDamageFactor (enshrouded_server.json gameSettings, group Rates): the next mining hit.
- `static readonly NightTimeDuration -> GateField<double>` — The world setting nightTimeDuration (enshrouded_server.json gameSettings, group Time): the day/night clock takes it...
- `static readonly PacifyAllEnemies -> GateField<bool>` — The world setting pacifyAllEnemies (enshrouded_server.json gameSettings, group Enemies): read every step.
- `static readonly PerkCostFactor -> GateField<double>` — The world setting perkCostFactor (enshrouded_server.json gameSettings, group Rates): the next upgrade.
- `static readonly PerkUpgradeRecyclingFactor -> GateField<double>` — The world setting perkUpgradeRecyclingFactor (enshrouded_server.json gameSettings, group Rates): the next salvage of...
- `static readonly PlantGrowthSpeedFactor -> GateField<double>` — The world setting plantGrowthSpeedFactor (enshrouded_server.json gameSettings, group Rates): read by the growth program.
- `static readonly PlayerBodyHeatFactor -> GateField<double>` — The world setting playerBodyHeatFactor (enshrouded_server.json gameSettings, group Player): max body heat, every step.
- `static readonly PlayerDivingTimeFactor -> GateField<double>` — The world setting playerDivingTimeFactor (enshrouded_server.json gameSettings, group Player): max oxygen, every step.
- `static readonly PlayerHealthFactor -> GateField<double>` — The world setting playerHealthFactor (enshrouded_server.json gameSettings, group Player): read whenever max health...
- `static readonly PlayerManaFactor -> GateField<double>` — The world setting playerManaFactor (enshrouded_server.json gameSettings, group Player): read whenever max mana is...
- `static readonly PlayerStaminaFactor -> GateField<double>` — The world setting playerStaminaFactor (enshrouded_server.json gameSettings, group Player): read whenever max stamina...
- `static readonly RandomSpawnerAmount -> GateField<int>` — The world setting randomSpawnerAmount (enshrouded_server.json gameSettings, group World): new random spawns.
- `static readonly ResourceDropStackAmountFactor -> GateField<double>` — The world setting resourceDropStackAmountFactor (enshrouded_server.json gameSettings, group Rates): the next loot roll.
- `static readonly ShroudTimeFactor -> GateField<double>` — The world setting shroudTimeFactor (enshrouded_server.json gameSettings, group Player): max Shroud time, every step.
- `static readonly TamingStartleRepercussion -> GateField<int>` — The world setting tamingStartleRepercussion (enshrouded_server.json gameSettings, group Other): the next startle.
- `static readonly ThreatBonus -> GateField<double>` — The world setting threatBonus (enshrouded_server.json gameSettings, group Enemies): read by the enemy programs.
- `static readonly TombstoneMode -> GateField<int>` — The world setting tombstoneMode (enshrouded_server.json gameSettings, group Survival): the next death.
- `static readonly WeatherFrequency -> GateField<int>` — The world setting weatherFrequency (enshrouded_server.json gameSettings, group World): new weather follows it.

## WorldState.Weather `1.0.0` — The `weather` fields.
- `static readonly Layer0 -> GateField<int>` — Weather layer 0: the index in Time.WeatherPhenomena of what it runs (-1: nothing).
- `static readonly Layer1 -> GateField<int>` — Weather layer 1: the index in Time.WeatherPhenomena of what it runs (-1: nothing).
- `static readonly Layer10 -> GateField<int>` — Weather layer 10: the index in Time.WeatherPhenomena of what it runs (-1: nothing).
- `static readonly Layer11 -> GateField<int>` — Weather layer 11: the index in Time.WeatherPhenomena of what it runs (-1: nothing).
- `static readonly Layer12 -> GateField<int>` — Weather layer 12: the index in Time.WeatherPhenomena of what it runs (-1: nothing).
- `static readonly Layer13 -> GateField<int>` — Weather layer 13: the index in Time.WeatherPhenomena of what it runs (-1: nothing).
- `static readonly Layer14 -> GateField<int>` — Weather layer 14: the index in Time.WeatherPhenomena of what it runs (-1: nothing).
- `static readonly Layer15 -> GateField<int>` — Weather layer 15: the index in Time.WeatherPhenomena of what it runs (-1: nothing).
- `static readonly Layer2 -> GateField<int>` — Weather layer 2: the index in Time.WeatherPhenomena of what it runs (-1: nothing).
- `static readonly Layer3 -> GateField<int>` — Weather layer 3: the index in Time.WeatherPhenomena of what it runs (-1: nothing).
- `static readonly Layer4 -> GateField<int>` — Weather layer 4: the index in Time.WeatherPhenomena of what it runs (-1: nothing).
- `static readonly Layer5 -> GateField<int>` — Weather layer 5: the index in Time.WeatherPhenomena of what it runs (-1: nothing).
- `static readonly Layer6 -> GateField<int>` — Weather layer 6: the index in Time.WeatherPhenomena of what it runs (-1: nothing).
- `static readonly Layer7 -> GateField<int>` — Weather layer 7: the index in Time.WeatherPhenomena of what it runs (-1: nothing).
- `static readonly Layer8 -> GateField<int>` — Weather layer 8: the index in Time.WeatherPhenomena of what it runs (-1: nothing).
- `static readonly Layer9 -> GateField<int>` — Weather layer 9: the index in Time.WeatherPhenomena of what it runs (-1: nothing).
