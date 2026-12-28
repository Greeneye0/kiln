# Players (Kiln.Players): part 2 of 2

## PlayerLeftEvent — A player left (disconnect, kick, shutdown).
- `Player { get; } -> Player` — The player who left, as they were last seen in game.
- `Sequence { get; } -> ulong` — kiln.players' running event number.
- `Step { get; } -> ulong` — The server-world step of the leave.

## PlayerLevelChangedEvent — A player's level changed: a natural level-up (the game's player_level), a Kiln change (`PlayerLevelChangedEvent.Request` is its id) or anything else the game did.
- `Entity { get; } -> EntityId` — The player's entity.
- `NewLevel { get; } -> int` — The level after the change.
- `OldLevel { get; } -> int` — The level before the change.
- `Player { get; } -> Player?` — The player (null if they left in the meantime).
- `Request { get; } -> ulong` — The Kiln request that caused it (`ProgressionResult.Request`), 0 = the game.
- `Step { get; } -> ulong` — The server-world step the change was seen in.

## PlayerLoginEvent `0.2.2` — A connection named its player for the first time (its account id or Steam id is known), on the server, while the player is still loading in.
- `AccountId { get; } -> ulong` — The game's account id from the player record, 0 when unknown.
- `Entity { get; } -> EntityId` — The player's entity, `EntityId.None` before the game made it.
- `HasKiln { get; } -> bool` — The connection proved Kiln (a Kiln client) by now.
- `Name { get; } -> string` — The player's name ("" when the game has not named it yet).
- `Reason { get; set; } -> string` — What a refused player is told.
- `SteamId { get; } -> ulong` — SteamID64 when Kiln.Players knows it, else 0.

## PlayerPermissions — The rights of a player's user group (`enshrouded_server.json` "userGroups"), as the game prints them after "logged in with Permissions:".
enum: None, KickBan, AccessInventories, EditBase, EditWorld, ExtendBase, ReceiveExp

## PlayerProgression — A player's progression (`Player.Progression`): reads and the changes an admin needs.
- `AddExperience(uint amount, ExperienceSource source = ExperienceSource.None) -> Task<ProgressionResult>` — Grants experience like a quest reward: the game levels the player up (one level per step).
- `Entity { get; } -> EntityId` — The player's entity.
- `Experience { get; } -> uint` — Experience into the current level; 0 when the entity is not a player in game.
- `ExperienceNeeded { get; } -> uint` — What the current level needs for the next one; 0 when the game has not set it yet or the entity is not a player in game.
- `GiveSkillPoints(int points) -> Task<ProgressionResult>` — Gives unspent skill points by unlocking whole, unowned knowledge rewards.
- `Level { get; } -> int` — The player's level; 0 when the entity is not a player in game.
- `Lock(uint node, bool force = false) -> Task<ProgressionResult>` — Locks a node (one level less).
- `Read() -> ProgressionSnapshot?` — The progression now, or null when the entity is not a player in game.
- `Respec() -> Task<ProgressionResult>` — Gives every spent point back (free, like the game's own reset).
- `SetExperience(uint experience) -> Task<ProgressionResult>` — Sets the experience into the current level.
- `SetLevel(int level) -> Task<ProgressionResult>` — Sets the level (1..cap) like the game's admin command: experience into the level 0.
- `SkillPoints { get; } -> int` — Unspent skill points.
- `Unlock(uint node, bool force = false) -> Task<ProgressionResult>` — Unlocks a node (one more level for a node with levels).
- `UnlockedNodes { get; } -> IReadOnlyList<UnlockedSkillNode>` — The nodes the player has unlocked (`Progression.UnlockedNodes`).

## PlayerProgressionChangedEvent `0.2.2` — A Kiln progression request (`Progression.AddExperience`, `Progression.SetExperience`, `Progression.GiveSkillPoints`) changed a player's experience or skill points.
- `After { get; } -> long` — The value after.
- `Before { get; } -> long` — The value before.
- `Involves(EntityId entity) -> bool` — Whether the event is about `entity`.
- `Origin { get; } -> string` — The id of the mod that made the request ("" when Kiln made it for no mod).
- `Player { get; } -> EntityId` — The player's entity.
- `Request { get; } -> ulong` — The Kiln request (`ProgressionResult.Request`).
- `What { get; } -> string` — `Experience` or `SkillPoints`.

## PlayerReviveResult `0.2.71` — Outcome of `Players.Revive`.
- `DisplayName { get; } -> string` — In words, never null or empty: "Revived" or "Not revived".
- `Health { get; } -> int` — The player's health when the result was read (-1 when it could not be read).
- `HealthMax { get; } -> int` — The player's maximum health when the result was read (-1 when it could not be read).
- `Ok { get; } -> bool` — True when the game's revive outcome ran on the player: its Health was set and RevivedPlayerEvent sent.
- `Player { get; } -> EntityId` — The player that was to be revived.
- `Reason { get; } -> string?` — Why the player was not revived; null when `PlayerReviveResult.Ok`.

## Players — Who is on the server (kiln.players).
- `static AimPoint(EntityId player, double maxRange = 50) -> AimTarget?` `0.2.56` — Where `player` aims, including the ground ring and creatures or other players in the way.
- `static All { get; } -> IReadOnlyList<Player>` — Players in game, in slot order.
- `static Available { get; } -> bool` — True when kiln.players is loaded and works on this game build (capability `kiln.players`).
- `static CharacterName(EntityId player) -> string?` `0.2.47` — The custom character name sent by this player's game, read now from the server's string table, not their platform name.
- `static Connected { get; } -> IReadOnlyList<Player>` — Every connection: joining, in game and leaving.
- `static Count { get; } -> int` — How many players are in game.
- `const DefaultAimRange = 50 -> double` `0.2.56` — The default reach of `Players.AimPoint` and `Players.GroundAimPoint`, in metres.
- `static Find(EntityId entity) -> Player?` — The player with this entity id (any state), or null.
- `static Find(string name) -> Player?` — The player with this name, or null.
- `static FindBySteamId(ulong steamId) -> Player?` — The player with this SteamID64, or null.
- `static FindPerson(PlayerRef person) -> Player?` `0.2.2` — The person `person` as a player in game now (their current session, whatever slot it has), or null while they are...
- `static GroundAimPoint(EntityId player, double maxRange = 50) -> AimTarget?` `0.2.57` — Where a player aims for placement, ignoring creatures and other players.
- `static InGameplayAvailable { get; } -> bool` `0.2.45` — True when kiln.players reads each in-game player's ready flag (`Player.IsInGameplay`): the capability row...
- `static IsDowned(EntityId player) -> bool` `0.2.71` — True when the player is downed now: the game marked them Dead (`PlayerStateId.Dead`) and they wait for a friend's...
- `static IsInvisible(EntityId player) -> bool` `0.2.56` — The player is held invisible now (`Players.SetInvisible` of any mod, or a status).
- `static IsPlayer(EntityId entity) -> bool` — True if the entity is a player in game.
- `static Joined -> Action<Player>` — A player logged in (their entity exists).
- `static JoinedOrPresent -> Action<Player>` `0.2.30` — Every player in game, once: first those already in game when you subscribe (a hot reload, a mod that starts late, a...
- `static Kick(PlayerRef player, string reason) -> Task<KickResult>` `0.2.2` — Kicks a player who is in game: Kiln sends a Kiln client the reason (its overlay shows it), then the game's login...
- `static LanguageOf(EntityId player) -> string?` `0.2.71` — The language a player's game shows its texts in, as that player's Kiln reported it to the server: a lower-case game...
- `static Left -> Action<Player>` — A player left (disconnect, kick, shutdown).
- `const MaxAimRange = 200 -> double` `0.2.56` — The longest reach accepted by `Players.AimPoint` and `Players.GroundAimPoint`, in metres.
- `static OnJumpSelecting(JumpSelectingHandler handler) -> IDisposable` `0.2.35` — Changes a candidate jump type before the caller consumes it.
- `static PositionOf(EntityId entity) -> WorldPosition?` — The player's position now (tick thread) or at the last step (other threads); null if the entity is not a player in...
- `static PreferredRespawnAltar() -> RespawnAltar?` `0.2.61` — The world's preferred spawn altar (since 0.2.0-dev.33.3): the Flame Altar the altar menu's "Set as preferred spawn...
- `static ResendWorld(EntityId player) -> bool` `1.0.0` — Sends `player` everything near them again.
- `static RespawnPointOf(EntityId player) -> RespawnPoint?` `0.2.56` — Where `player` respawns (since 0.2.0-dev.32.37): the respawn point the game keeps for the character (a Flame Altar...
- `static Revive(EntityId player, float healthShare, EntityId reviver = default(EntityId)) -> Task<PlayerReviveResult>` `0.2.71` — Revives a downed player: the game's own revive outcome, as when a friend has finished holding revive, with no hold...
- `const ReviveCapability = "players.revive" -> string` `0.2.71` — The row of `Players.Revive`: Kiln's revive program can run (reported by Kiln.Abilities).
- `static ReviveTargetOf(EntityId reviver) -> EntityId` `0.2.71` — The downed player `reviver` is holding revive on now (since 0.2.0-dev.33.23): `EntityId.None` when they are reviving...
- `static SendRangeOf(EntityId player) -> SendRange?` `1.0.0` — How far the game sends `player` things now, and whether it has cut that range.
- `static SetInvisible(EntityId player, bool invisible) -> void` `0.2.56` — Makes `player` invisible to everyone, or visible again (since 0.2.0-dev.32.37): the game's own invisibility, so...
- `static SetRespawnAltar(EntityId player, EntityId altar) -> Task<RespawnChoiceResult>` `0.2.61` — Makes `altar` the world's preferred spawn altar on behalf of `player`, as the altar menu's "Set as preferred spawn...
- `static Source { get; } -> PlayerSource` — Where the data comes from on this build.

## Players.Diagnostics — Diagnostics and testing: status, raw records, the log tracker.
- `static ProbePosition(EntityId entity) -> WorldPosition?` — The position path used for players (GetEntityTransform on the captured server world), for any entity: checks it on a...
- `static RawSlot(int slot) -> PlayerSlotRaw?` — One player record as the game holds it.
- `static ReplayLog(IReadOnlyList<string> messages) -> (IReadOnlyList<Player> Players, IReadOnlyList<PlayerEvent> Events)` — Runs a fresh copy of the service's game-log tracker over `messages` (one game log message each; "\n" inside one is...
- `static Status { get; } -> PlayersStatus?` — What the service can do and saw last; null when kiln.players is not loaded.

## PlayerSkillsChangedEvent — A player's unlocked skill nodes changed (seen as a change of the points they spent): the player's own skill tree, a Kiln change or the game's reset.
- `Entity { get; } -> EntityId` — The player's entity.
- `NewPointsSpent { get; } -> int` — The skill points the unlocked nodes cost after the change.
- `OldPointsSpent { get; } -> int` — The skill points the unlocked nodes cost before the change.
- `Player { get; } -> Player?` — The player (null if they left in the meantime).
- `Request { get; } -> ulong` — The Kiln request that caused it (`ProgressionResult.Request`), 0 = the game (or not known).
- `Step { get; } -> ulong` — The server-world step the change was seen in.

## PlayerSlotRaw — One raw player record and its BasicPlayerInfos entry (diagnostics).
- `PlayerSlotRaw()`
- `PlayerSlotRaw(uint Handle, uint Peer, uint State, uint UserGroup, uint Permissions, uint Entity, uint NameLength, ulong AccountId, uint InfoEntity, uint InfoHandle, uint InfoAdminByte, uint InfoNonZeroBytes)`
- `AccountId { get; init; } -> ulong` — The record's account id.
- `Entity { get; init; } -> uint` — The player entity (0 until it is spawned).
- `Handle { get; init; } -> uint` — The record's connection handle.
- `InfoAdminByte { get; init; } -> uint` — The whole admin byte of the BasicPlayerInfos entry.
- `InfoEntity { get; init; } -> uint` — The entity in the BasicPlayerInfos entry of this slot.
- `InfoHandle { get; init; } -> uint` — The handle in the BasicPlayerInfos entry of this slot.
- `InfoNonZeroBytes { get; init; } -> uint` — How many bytes of the BasicPlayerInfos entry are not zero.
- `NameLength { get; init; } -> uint` — The length of the name in the record.
- `Peer { get; init; } -> uint` — The machine (peer) handle of the connection.
- `Permissions { get; init; } -> uint` — The record's permission bits (see `PlayerPermissions`).
- `State { get; init; } -> uint` — The record's state: 0 free, 1 loading, 2 waiting for login, 3 in game, 4 removing entity, 5 removing, 6 failed.
- `UserGroup { get; init; } -> uint` — The record's user group id.

## PlayerSnapshot — What a player was doing at one moment.
- `Action { get; } -> PlayerAction?` — The action it runs now; null when none.
- `Active { get; } -> IEnumerable<PlayerStateId>` — Every state on right now, with raw ids for states this Kiln has no name for.
- `BodyHeat { get; } -> int?` — The player's body heat; null when the vitals could not be read.
- `BodyHeatMax { get; } -> int?` — The player's maximum body heat; null when the vitals could not be read.
- `CanDive { get; } -> bool?` — The player can dive now; null when unknown.
- `CanSwim { get; } -> bool?` — The player can swim now; null when unknown.
- `Check(PlayerStateId state) -> bool?` — True or false, or null when this state cannot be read here: a state this game build does not have, or a source that...
- `Comfort { get; } -> int?` — The player's comfort value as the game holds it; null when the vitals could not be read.
- `Entity { get; } -> EntityId` — The player's entity.
- `Health { get; } -> int?` — The player's health; null when the vitals could not be read.
- `HealthMax { get; } -> int?` — The player's maximum health; null when the vitals could not be read.
- `Is(PlayerStateId state) -> bool` — True when the player is in this state; false when not, or when it is unknown (see `PlayerSnapshot.Check`).
- `JumpCount { get; } -> int?` — Jumps since the last landing.
- `Level { get; } -> int?` — The player's level; null when the vitals could not be read.
- `Mana { get; } -> int?` — The player's mana; null when the vitals could not be read.
- `ManaMax { get; } -> int?` — The player's maximum mana; null when the vitals could not be read.
- `Origin { get; } -> PlayerStateOrigin` — Where the read came from: the server, a client's prediction or a replicated copy.
- `Oxygen { get; } -> int?` — The player's oxygen; null when the vitals could not be read.
- `OxygenMax { get; } -> int?` — The player's maximum oxygen; null when the vitals could not be read.
- `RawValue(PlayerStateSource source) -> ulong?` — The source's raw value: a bit mask or an enum value; null when unknown.
- `ShroudResistance { get; } -> int?` — The game's FogResistance value.
- `ShroudResistanceMax { get; } -> int?` — The highest `PlayerSnapshot.ShroudResistance` the player can have; null when the vitals could not be read.
- `ShroudTimeLeft { get; } -> TimeSpan?` — The Shroud timer the game shows: `PlayerSnapshot.ShroudResistance` in seconds.
- `SpecialAbility { get; } -> int?` — The player's special ability meter; null when the vitals could not be read.
- `SpecialAbilityMax { get; } -> int?` — The special ability meter's maximum; null when the vitals could not be read.
- `Stamina { get; } -> int?` — The player's stamina; null when the vitals could not be read.
- `StaminaMax { get; } -> int?` — The player's maximum stamina; null when the vitals could not be read.
- `WaterDepth { get; } -> float?` — Water depth at the player, metres; null when unknown.

## PlayerSource — Where kiln.players gets its data on this game build.
enum: None, Records, GameLog

## PlayersStatus — What kiln.players can do on this build, and what it saw last.
- `PlayersStatus(PlayerSource Source, bool Records, bool AdminBit, bool Positions, bool GameLog, bool SingletonMapAgrees, bool LayoutConsistent, int Slots, int InGame, int Connected, ulong LastSequence, ulong Scans, ulong LogLines, ulong LogLinesMatched, bool WorldCaptured, bool ServerPlayersCaptured, bool BasicPlayerInfosCaptured, bool Simulated)`
- `AdminBit { get; init; } -> bool` — The game's BasicPlayerInfos was found, so `Player.IsAdmin` can be read.
- `BasicPlayerInfosCaptured { get; init; } -> bool` — The game's `BasicPlayerInfos` singleton was captured.
- `Connected { get; init; } -> int` — How many records were in use at the last scan: joining, in game and leaving.
- `GameLog { get; init; } -> bool` — kiln.players follows the game log.
- `InGame { get; init; } -> int` — How many players were in game at the last scan.
- `LastSequence { get; init; } -> ulong` — The newest event number (0: none yet).
- `LayoutConsistent { get; init; } -> bool` — The last scan found every record consistent.
- `LogLines { get; init; } -> ulong` — How many game log lines were seen.
- `LogLinesMatched { get; init; } -> ulong` — How many log lines the log tracker understood.
- `Positions { get; init; } -> bool` — Positions work (the entity transform and the server world resolved).
- `Records { get; init; } -> bool` — The game's player records were found (the layout resolved and the singleton was captured).
- `Scans { get; init; } -> ulong` — How many scans were done.
- `ServerPlayersCaptured { get; init; } -> bool` — The game's `ServerPlayers` singleton (the first player record) was captured.
- `Simulated { get; init; } -> bool` — The lab simulation is on: players are replayed from a log file.
- `SingletonMapAgrees { get; init; } -> bool` — The world's singleton map gives the same objects the registration hook saw.
- `Slots { get; init; } -> int` — How many player slots the game has (16 on this build).
- `Source { get; init; } -> PlayerSource` — Where the player data comes from on this build.
- `WorldCaptured { get; init; } -> bool` — The server world object was captured.

## PlayerState — Where a player is in joining and leaving.
enum: Joining, InGame, Leaving

## PlayerStateChangedEvent — Any player state changed: `PlayerStateChangedEvent.State` was entered or left.
- `Entered { get; } -> bool` — True: the player entered `PlayerStateChangedEvent.State`.
- `Left { get; } -> bool` — The player left `PlayerStateChangedEvent.State` (`PlayerStateChangedEvent.Entered` is false).
- `Name { get; } -> string` — The game's name of the state.
- `Player { get; } -> Player` — The player whose state changed.
- `Snapshot { get; } -> PlayerSnapshot` — Everything else at that moment (states and action; health only in a read of its own).
- `Source { get; } -> PlayerStateSource` — Where the state comes from: the game's enum and field that hold it.
- `State { get; } -> PlayerStateId` — The state that was entered or left.
- `Step { get; } -> ulong` — The world step the change was seen in.

## PlayerStateId — A state a player can be in.
enum: None, Grounded, Jumping, Blocking, Dodging, ParryOportunity, BlockOpportunity, Exhausted, Dead, Sheltered, Sitting, PlayingInstrument, Sleeping, Spawning, InFog, InShroud, InSafeZone, InSaveZone, Mining, Warm, Wet, Soaked, Cold, Freezing, InSneakMode, Sneaking, Unhappy, HasAggro, InCombat, InRangeCombat, InRangeCombatPreparing, InRangeCombatShooting, InRangeCombatKeepTarget, HeavyAttack, InSnappingLerp, Cooking, Falling, HeadDiving, Climbing, ClimbingTransition, Attached, Gliding, HangGliding, AttachedToHook, Grappling, Flying, InTurnSequence, InStopSequence, InStartSequence, FloatingOnWater, UnderWater, Underwater, Suffocating, CanPayUsageCosts, Invisible, EnemyPrepareAttack, IsAnythingAbove, IsReadyForGameplay, IsActionOpportunityTriggered, WantsToMove, Strafing, IsNearBuildingZone, HandsFree, IsWorking, Petting, IsSequenceTriggerInputActive, IsChargingFishingRod, IsFishing, IsHoldingFish, FreezeLeaningDirection, LocomotionWalking, LocomotionSliding, Sliding, LocomotionFalling, LocomotionFlying, LocomotionHangGliding, LocomotionHookPulling, LocomotionHookSwinging, ClimbingWall, LocomotionClimbingWall, ClimbingLadder, LocomotionClimbingLadder, LocomotionSwimming, Swimming, Diving, LocomotionDiving, LocomotionBuildingFlying, IsSpawned, InFullScreenUi, UiCoverRequest, CanHeadDiveHere, CanTriggerHeadDive, CanTriggerHookShot, CanTriggerGlider, CanAreaLootHere, IsSkyDiving, InBlueprintSnappingMode, InVoxelGridSnappingMode, WantsToSprint, WantsToWalk, IsSprinting, Sprinting, InTargetLockCombatMode, QueueFireRangedShot, HasRangedWeaponFeedbackBeenSent, IsOutsideSafeZone, IsInBigDungeon, IsInDeepSubmergeMaterial, HideHelmet, HideUpperbodyArmour, HideLowerbodyArmour, HideFeetArmour, HideGloves, MotionLveRunning, MotionSprinting, MotionWadingInWater, MotionOffBalance, MotionMovingTowardsHole, MotionAirwolfActive, MotionIsUpdraftDepleted, MotionWantsToMove, MotionOnVoxelStairs, ClientUiIsInMultiToolBuildingMenu, ClientUiIsInBlueprintMenu, ClientUiIsInLogicScrewdriverMode, ClientUiIsInLootingMenu, ClientUiIsInFreeCam, ClientUiIsInFirstPerson, ClientUiIsInBuildingDetailTranslationMode, ClientUiIsInBuildingDetailRotationMode, ClientUiIsLockCombatTargetBindingEnabled, AbilityCanTriggerPrimary, AbilityCanTriggerHeavy, AbilityCanTriggerSecondary, AbilityCanTriggerSpecialAbility, AbilityCanRangedCombatShoot, AbilityCanUseTool, AbilityCanEvade, AbilityCanBlock, AbilityCanUseLongerStunParry, AbilityCanJump, AbilityCanTriggerGlider, AbilityCanInteract, AbilityCanSprint, AbilityCanSneak, AbilityCanStandUp, AbilityCanSit, AbilityCanClimb, AbilityCanTriggerStunBreak, AbilityCanExternallyAbortSequence, AbilityCanAbortSequenceByDeath, AbilityCanShowHitReaction, AbilityCanChangeCombatTargetOrHardLockCandidate, AbilityCanChangeVisceralTarget, AbilityCanChangeInteractionTarget, AbilityCanChangeBuildingCursor, AbilityCanRecharge, AbilityCanMove, AbilityCanRotate, AbilityCanCancel, InputMainhandAction, InputMainhandAction_Tap, InputMainhandAction_Hold, InputMainhandAction_Release, InputSecondaryBuildingAction, InputContextualAction, InputContextualAction_Tap, InputContextualAction_Hold, InputAreaLoot, InputSpecialAbility, InputSpecialAbility_Tap, InputSpecialAbility_Hold, InputDropItem, InputCancelAction, InputQuickUse0, InputQuickUse1, InputQuickUse2, InputQuickUse3, InputQuickUse4, InputQuickUse5, InputQuickUse6, InputQuickUse7, InputQuickUse0_Release, InputQuickUse1_Release, InputQuickUse2_Release, InputQuickUse3_Release, InputQuickUse4_Release, InputQuickUse5_Release, InputQuickUse6_Release, InputQuickUse7_Release, InputBlock, InputEvade, InputJump, InputHeadDive, InputSwimStartDiving, InputDiveAscend, InputDiveDescend, InputGlider, InputRespawn, InputBuildingModeFly, InputBuildingUndo, InputBuildingBlueprintSnapping, InputBuildingVoxelGridSnapping, InputLockCombatTarget, InputCombatTargetSelect1dLeft, InputCombatTargetSelect1dRight, InputCombatTargetSelect2dLeft, InputCombatTargetSelect2dRight, InputCombatTargetSelect2dUp, InputCombatTargetSelect2dDown, InputRangedCombatArm, InputRangedCombatShoot, InputRangedCombatShoot_Tap, InputSprint, InputWalk, InputSneak, ActionInvalid, ActionPrimary, ActionPrimary_Tap, ActionPrimary_Hold, ActionHeavy, ActionSecondary, ActionTool, ActionEvade, ActionBlock, ActionParry, ActionJump, ActionGlider, ActionInteract, ActionInteractHold, ActionDismantle, ActionSpecialAbility, ActionDropItem, ActionSneak, ActionSit, ActionClimb, ActionHitReaction, ActionRespawn, ActionExternalTrigger, ActionParried, ActionExternalAbortAndOverride, ActionDeath, ActionParriedOverride, JumpInvalid, JumpDefault, JumpDoubleDefault, JumpDoubleSprint, JumpDoubleMountain, JumpSprint, JumpDefaultSubmerged, JumpStruggleSubmerged, JumpGlider, JumpHookSwingEnter, JumpHookSwingDefaultExit, JumpHookSwingSprintExit, JumpLadderClimbing, JumpFreeClimbing, JumpMountain, JumpSlide, JumpAttack, JumpAirwolf, JumpNpcMovement, JumpJumpPad, SpeedZero, SpeedSneak, SpeedWalk, SpeedRun, SpeedSprint, SpeedSwim, SpeedDive, SpeedSwimSlow, SpeedDiveSlow, SpeedSwimSprint, SpeedDiveSprint, SpeedCombat, SpeedPatrol, SpeedFlee, SpeedCustom, ColliderDefault, ColliderSitting, ColliderLying, ColliderEvading, ColliderClimbingWall, ColliderDeath, ColliderInvisible, ColliderSwimming, ColliderDivingAlive, ColliderDivingDeath, ColliderFlying, ClimbInvalid, ClimbEnter, ClimbClimb, ClimbExit, ClimbTypeInvalid, ClimbTypeWall, ClimbTypeLadder, HookInvalid, HookEnter, HookUpdate, HookExit, HookTypeNone, HookTypePullToggleEntity, HookTypePullTarget, HookTypePullSelf, HookTypeSwingSelf, HookTypeAuto, RangedHolster, RangedAim, RangedAimAndCharge, RangedFire, RangedFireEaseOut, FishingInvalid, FishingIdle, FishingFishingMinigame, FishingAim, FishingAimAndCharge, FishingWaitForCastAvailable, FishingAbortPreHooked, FishingPreGame, FishingPrepareCastFloat, FishingCastFloat, FishingWaitForFloatToLand, FishingWaitForValidFloatLocation, FishingPreGame_EnsureFloatInWater, FishingReadSpawnTable, FishingSpawnFish, FishingWaitFishSpawned, FishingWaitForFish, FishingWaitForFishAttracted, FishingWaitForFishHooked, FishingFishHooked, FishingConsumeBait, FishingWaitHookInput, FishingAdvancedMinigame, FishingWaitPullCloser, FishingPreparePullCloser, FishingPullCloser, FishingInitMinigame, FishingInitFightStage, FishingDecideOutbreak, FishingOutbreak, FishingFinalHook, FishingStartReelIn, FishingReelIn, FishingFinishReelIn, FishingFloatReturned, FishingVictory, FishingWaitForPlayerInteraction, FishingWaitForLootFish, FishingWaitForDiscardFish, FishingEmergencyExit, CookingFlagReceivedSpawnCookEvent, CookingFlagReceivedStartCookEvent, CookingFlagIsCooking, CookingFlagCanCook, ReviveInvalid, ReviveReviving, ReviveGettingRevived, FogNone, FogNoneTemporary, FogDangerous, FogDeath, TemperatureNormal, TemperatureFreezing, Airborne, Attacking, Casting, UsingItem, InBase, Rested, Fed, HasDebuff, Hungry

## PlayerStateInfo — One state the running game has.
- `PlayerStateInfo(PlayerStateId Id, PlayerStateSource Source, ulong Raw, string GameName, bool IsFlag, bool NamedByKiln)`
- `GameName { get; init; } -> string` — The game's own name of the value.
- `Id { get; init; } -> PlayerStateId` — Use it with `Player.Is`; a state only a newer game build has is a value without a name in the enum.
- `IsFlag { get; init; } -> bool` — True: a bit, any number can be on.
- `NamedByKiln { get; init; } -> bool` — False: this build of Kiln has no constant for it (a newer game).
- `Raw { get; init; } -> ulong` — Its bit number or value in that field, as the running game numbers it.
- `Source { get; init; } -> PlayerStateSource` — The game's enum and field it comes from.

## PlayerStateOrigin — Where a state read came from.
enum: Server, ClientPrediction, Replicated

## PlayerStates — Player state on any entity id.
- `static AimOf(EntityId player) -> PlayerAim?` `0.2.2` — Where a player's camera is and where it looks (`PlayerAim`): read now from the player's `PlayerInput.fromClient.camera`.
- `static All { get; } -> IReadOnlyList<PlayerStateInfo>` — Every state the running game has, read from its reflection, with what this Kiln calls them.
- `static AutoCollectOf(EntityId player) -> PlayerAutoCollect?` `1.0.0` — The player's "auto-collect loose loot" option as the server applies it: the player's own choice in the game's menu...
- `static Available { get; } -> bool` — True when kiln.playerstate is loaded and read at least one source from the running game.
- `static BuffsGivenBy(PlayerItem item) -> IReadOnlyList<PlayerBuff>` — The buffs an item gives through its ItemInfo.equipment.appliedBuff.
- `static BuffsOf(EntityId player) -> IReadOnlyList<PlayerBuff>` — Every buff on the player, from the game's buff slots (and Kiln's expanded buff bank when active).
- `static Check(EntityId player, PlayerStateId state) -> bool?` — True or false, or null when it cannot be read: no such player, or the state does not exist here.
- `static ClientActions { get; } -> IReadOnlyList<PlayerClientActionInfo>` — The actions a client can send on this build, named by the game's own fields: "changeEquipmentAction"...
- `static EndUpdraft(EntityId player) -> bool` `1.0.0` — Ends the updraft that is lifting the player: its action stops and the pushes it still had are taken away.
- `static EnemiesNear(EntityId player, double reach = 20) -> IReadOnlyList<NearbyEnemy>?` `1.0.0` — The enemies near a player, nearest first, by the rule the game has for tools that may not be used with enemies...
- `const EnemiesNearbyReach = 20 -> double` `1.0.0` — How far the game itself looks for "enemies nearby": this many metres to each side, up and down (a box, not a ball).
- `static EquipmentOf(EntityId player) -> PlayerEquipment?` — What the player has equipped and holds.
- `static Find(string gameName, PlayerStateSource source = PlayerStateSource.None) -> PlayerStateId?` — Finds a state by the game's name, in one source or in all (the first match).
- `const GearVisibilityCapability = "players.gear_visibility" -> string` `0.2.58` — Capability row for per-slot gear visibility writes (`players.gear_visibility`): requires `kiln.playerstate`...
- `static GearVisibilityOf(EntityId player) -> PlayerGearVisibility?` `0.2.58` — Reads the player's current per-slot gear visibility from `PlayerState.playerStateMask`.
- `static InfoOf(PlayerStateId state) -> PlayerStateInfo?` — The state's row in `PlayerStates.All`; null when the running game does not have it.
- `static InputFields { get; } -> PlayerInputFields` `0.2.58` — The fields the server input reader can obtain on this build.
- `static InputOf(PlayerInputSession session) -> PlayerInputSample` `0.2.58` — Reads the latest server input for this connection.
- `static InputSessionOf(EntityId player) -> PlayerInputSession?` `0.2.58` — Captures the current server connection for an entity.
- `static InUpdraft(EntityId player) -> bool` `1.0.0` — Whether a glider updraft is lifting the player: the game runs the updraft's action, or one of its upward pushes is...
- `static Is(EntityId player, PlayerStateId state) -> bool` — True when the player is in the state; false when not, or when unknown.
- `static NameOf(PlayerStateId state) -> string` — The game's name of a state, also for one this Kiln has no constant for.
- `static Raw(PlayerStateSource source, int raw) -> PlayerStateId` — The id of a raw bit or value of a source, with or without a constant in this Kiln.
- `static Read(EntityId player) -> PlayerSnapshot?` — Reads a player now (the world's thread), or gives the last tick's copy (other threads; null until there is one).
- `static ReleaseAutoCollect(EntityId player) -> bool` `1.0.0` — Hands the auto-collect option back to the player: from the next step the choice in their own menu decides again.
- `static ReleaseGear(EntityId player, PlayerGearSlots slots) -> bool` `0.2.62` — Hands gear slots back to the player (since 0.2.0-dev.33.4).
- `static ReleaseGear(Player player, PlayerGearSlots slots) -> bool` `0.2.62` — Session-pinned overload of `PlayerStates.ReleaseGear`: returns false when that session ended or the entity slot...
- `static SetAutoCollect(EntityId player, bool on) -> bool` `1.0.0` — Decides the player's auto-collect option on the server until `PlayerStates.ReleaseAutoCollect`, the player leaving...
- `static SetGearVisibility(EntityId player, PlayerGearSlots slots, PlayerGearSlots hidden) -> Task<PlayerGearVisibilityResult>` `0.2.58` — Atomically updates all gear slots selected by `slots` to the hidden/shown states in `hidden` (restricted to `slots`)...
- `static SetGearVisibility(EntityId player, PlayerGearSlots slots, bool hidden) -> Task<PlayerGearVisibilityResult>` `0.2.58` — Requests a tracked server write for the selected slots.
- `static SetGearVisibility(Player player, PlayerGearSlots slots, PlayerGearSlots hidden) -> Task<PlayerGearVisibilityResult>` `0.2.58` — Session-pinned batch overload of `PlayerStates.SetGearVisibility`.
- `static SetGearVisibility(Player player, PlayerGearSlots slots, bool hidden) -> Task<PlayerGearVisibilityResult>` `0.2.58` — Session-pinned overload of `PlayerStates.SetGearVisibility`: verifies that `player` is still the live session...
- `static SetGearVisibility(PlayerRef player, PlayerGearSlots slots, PlayerGearSlots hidden) -> Task<PlayerGearVisibilityResult>` `0.2.58` — Identity-checked batch overload of `PlayerStates.SetGearVisibility` for a `PlayerRef`.
- `static SetGearVisibility(PlayerRef player, PlayerGearSlots slots, bool hidden) -> Task<PlayerGearVisibilityResult>` `0.2.58` — Identity-checked overload of `PlayerStates.SetGearVisibility` for a `PlayerRef`: refuses offline or stale session...
- `static SourceOf(PlayerStateId state) -> PlayerStateSource` — Which source a state belongs to.
- `static Status { get; } -> PlayerStateServiceStatus?` — What works on this build.

## PlayerStates.Diagnostics — Diagnostics and testing.
- `static Bench(IReadOnlyList<EntityId> players, bool motion, bool input, bool extra) -> long` — One native read of these players, as the watch does it: nanoseconds.
- `static LastPumpNanoseconds { get; } -> long` — Time of the last full pump of the events, nanoseconds (0 when nothing subscribes).
- `static PumpRuns { get; } -> long` — Ticks in which the pump ran.
- `static PumpTotalNanoseconds { get; } -> long` — The per-tick pump's total time, nanoseconds, native reads included.
- `static Watch(EntityId entity, bool on = true) -> void` — Scans an entity with no player record too (a spawned player character in a test lab), so its changes raise the events.

## PlayerStateServiceStatus — What kiln.playerstate can do on this build.
- `PlayerStateServiceStatus(bool Reflection, bool Cancel, bool SequenceNames, bool ItemDetails, int Sources, ulong Scans, ulong PlayersRead, string Detail)`
- `Cancel { get; init; } -> bool` — A `PlayerActionEvent` can be canceled (the game's reset of a running sequence resolved).
- `ClientActionCancel { get; init; } -> bool` — A `PlayerClientActionEvent` can be canceled: the point right before the game's programs, where Kiln holds a client's...
- `Detail { get; init; } -> string` — What did not resolve, in words.
- `ItemDetails { get; init; } -> bool` — Item details can be read (`PlayerItem.Name`, `PlayerItem.Category`, `PlayerItem.SlotType`).
- `PlayersRead { get; init; } -> ulong` — How many player reads were done.
- `Reflection { get; init; } -> bool` — Field offsets and enum names came from the game's reflection.
- `Scans { get; init; } -> ulong` — How many scans were done.
- `SequenceNames { get; init; } -> bool` — Sequence names can be read (`PlayerAction.SequenceName`).
- `Sources { get; init; } -> int` — How many state sources resolved.

## PlayerStateSource — Where a state comes from.
enum: None, Actor, Locomotion, Player, Motion, ClientUi, Ability, Input, Action, Jump, Speed, Collider, Climb, ClimbType, Hook, HookType, Ranged, Fishing, CookingFlag, Revive, Fog, Temperature, Derived

## PlayerUnbannedEvent `0.2.2` — An entry left Kiln's ban list (`Bans.Remove`; not when one runs out).
- `Ban { get; } -> BanEntry` — The entry that was removed.
- `By { get; } -> string` — Who removed it.

## Progression — Level, experience, skill tree and skill points of the players in game (kiln.progression).
- `static AddExperience(EntityId entity, uint amount, ExperienceSource source = ExperienceSource.None, bool sendEvent = true) -> Task<ProgressionResult>` — Grants experience like a quest reward: the game counts it in its next step and levels the player up, one level per step.
- `static Available { get; } -> bool` — True when any part of kiln.progression works on this build (see `Progression.Status`; capability `kiln.progression`).
- `static CheckBuild(EntityId player, IReadOnlyList<SkillBuildNode> build) -> SkillBuildCheck` `0.2.39` — Can `player`'s skill tree be raised to `build` with `Progression.Unlock` (without force), and in which order: a...
- `static CheckBuildAfterReset(EntityId player, IReadOnlyList<SkillBuildNode> build) -> SkillBuildCheck` `0.2.60` — The same check as `Progression.CheckBuild` against an empty tree: it answers "would this build be valid after a...
- `static FindNode(uint id) -> SkillNode?` — The node with this id, or null.
- `static Get(EntityId entity) -> ProgressionSnapshot?` — A player's progression, or null when the entity is not a player in game.
- `static GiveSkillPoints(EntityId entity, int points) -> Task<ProgressionResult>` — Gives unspent skill points by unlocking whole, unowned knowledge rewards, at most...
- `static Lock(EntityId entity, uint node, bool force = false) -> Task<ProgressionResult>` — Locks a node for a player (one level less for a node with levels).
- `const MaxBuildNodes = 512 -> int` `0.2.39` — The most nodes `Progression.CheckBuild` takes.
- `static ParseNode(string text) -> SkillNode?` — Parses a node given as "0x1234abcd", hex digits ("ffd5f940") or a decimal id; null when it is not in the tree.
- `static Respec(EntityId entity) -> Task<ProgressionResult>` — Locks every node and gives the spent points back, free, like the game's own reset.
- `static SetExperience(EntityId entity, uint experience) -> Task<ProgressionResult>` — Sets a player's experience into the current level.
- `static SetLevel(EntityId entity, int level) -> Task<ProgressionResult>` — Sets a player's level (1 to the cap), like the game's admin command: experience into the level goes to 0.
- `static Status { get; } -> ProgressionStatus?` — What works and the counters; null when kiln.progression is not loaded.
- `static Tree { get; } -> IReadOnlyList<SkillNode>` — The game's skill tree (empty before the server world's first step).
- `static Unlock(EntityId entity, uint node, bool force = false) -> Task<ProgressionResult>` — Unlocks a node for a player (one more level for a node with levels).
- `static UnlockedNodes(EntityId entity) -> IReadOnlyList<UnlockedSkillNode>` — The nodes a player has unlocked (tick thread).

## Progression.Diagnostics — Diagnostics and tests.
- `const AttrExperience = 2379078388 -> uint` — The game's attribute ids of the progression attributes (sigdb players/attr.*).
- `const AttrGranted = 494784770 -> uint` — The game's attribute ids of the progression attributes (sigdb players/attr.*).
- `const AttrLevel = 1917580648 -> uint` — The game's attribute ids of the progression attributes (sigdb players/attr.*).
- `const AttrNeeded = 74596194 -> uint` — The game's attribute ids of the progression attributes (sigdb players/attr.*).
- `static ExperienceForLevel(int level) -> (uint Needed, int Cap)` — The game's own experience table: what `level` needs for the next level, and the level cap.
- `static ProbeAttributes(bool level, uint[] storage, uint setId = 0, uint setValue = 0) -> Progression.Diagnostics.AttrProbe` — The game's attribute lookup and formula re-run on a scratch Experience (`level` false, 3 values) or Level (true, 2...

## Progression.Diagnostics.AttrProbe — What `Diagnostics.ProbeAttributes` found: the root id, the storage after the write, and the storage slot of level / experience / granted / needed (-1: not in this...
- `AttrProbe()`
- `AttrProbe(uint Root, uint[] Storage, int[] Slots)`
- `Root { get; init; } -> uint` — The component's attribute root id.
- `Slots { get; init; } -> int[]` — The storage slot of level, experience, granted and needed, in that order; -1 where the component has none.
- `Storage { get; init; } -> uint[]` — The component's values after the write and the game's formulas re-ran (3 for an Experience component, 2 for a Level...

## ProgressionOp — What a progression request does.
enum: SetLevel, AddExperience, SetExperience, GiveSkillPoints, Unlock, Lock, Respec

## ProgressionResult — What a progression request did.
- `ProgressionResult(ulong Request, ProgressionOp Op, EntityId Entity, bool Ok, string Status, int Applied, int Steps, ProgressionSnapshot? Before, ProgressionSnapshot? After, string Reason)`
- `After { get; init; } -> ProgressionSnapshot?` — The player's progression after the change; null when the game gave none (a request refused before it ran) or when...
- `Applied { get; init; } -> int` — SetLevel: the level set.
- `Before { get; init; } -> ProgressionSnapshot?` — The player's progression before the change; null when the game gave none (a request refused before it ran).
- `Entity { get; init; } -> EntityId` — The player's entity.
- `Ok { get; init; } -> bool` — The request did what it asked.
- `Op { get; init; } -> ProgressionOp` — What the request did.
- `Reason { get; init; } -> string` — Why the request failed, in words.
- `Request { get; init; } -> ulong` — The request's id; 0 when the request was refused before it was queued.
- `Status { get; init; } -> string` — A short code for the outcome: `ok`, `invalid`, `not_found`, `unavailable`, `wrong_thread`, `busy` or `internal`.
- `Steps { get; init; } -> int` — How many server-world steps passed from the request to its result.

## ProgressionSnapshot — A player's progression as the game holds it, read at `ProgressionSnapshot.Step`.
- `ProgressionSnapshot(EntityId Entity, int Level, int LevelCap, uint Experience, uint ExperienceNeeded, uint ExperiencePending, int SkillPoints, int SkillPointsTotal, int SkillPointsSpent, int SkillPointsFromLevel, int SkillPointsFromKnowledge, int SkillPointsPerLevel, int UnlockedNodes, int GivableSkillPoints, bool HasLevel, bool HasSkills, bool HasPoints, bool HasKnowledge, bool AtLevelCap, bool OverBudget, bool IsSnapshot, ulong Step)`
- `AtLevelCap { get; init; } -> bool` — The player is at the level cap: the game discards new experience.
- `Entity { get; init; } -> EntityId` — The player's entity.
- `Experience { get; init; } -> uint` — Experience into the current level.
- `ExperienceNeeded { get; init; } -> uint` — What the current level needs for the next one (0: the game has not set it yet).
- `ExperiencePending { get; init; } -> uint` — Granted experience the game's player_level counts in the next step.
- `GivableSkillPoints { get; init; } -> int` — What `PlayerProgression.GiveSkillPoints` can still add.
- `HasKnowledge { get; init; } -> bool` — The givable skill points are valid.
- `HasLevel { get; init; } -> bool` — The level and experience values are valid.
- `HasPoints { get; init; } -> bool` — The skill point totals are valid.
- `HasSkills { get; init; } -> bool` — The spent points and the node count are valid.
- `IsSnapshot { get; init; } -> bool` — The values come from the last snapshot (read from another thread than the tick thread), not live.
- `Level { get; init; } -> int` — The player's level.
- `LevelCap { get; init; } -> int` — The game's player level cap.
- `OverBudget { get; init; } -> bool` — The unlocked nodes cost more than the player has (`SkillPointsSpent` is above `SkillPointsTotal`): at the player's...
- `SkillPoints { get; init; } -> int` — Unspent skill points: `ProgressionSnapshot.SkillPointsTotal` - `ProgressionSnapshot.SkillPointsSpent` (negative: the...
- `SkillPointsFromKnowledge { get; init; } -> int` — From the player's skill-point knowledge (wells, "additional skill point" rewards).
- `SkillPointsFromLevel { get; init; } -> int` — SkillPointsPerLevel x (Level - 1).
- `SkillPointsPerLevel { get; init; } -> int` — The skill points each level above 1 gives.
- `SkillPointsSpent { get; init; } -> int` — The points the unlocked nodes cost.
- `SkillPointsTotal { get; init; } -> int` — The skill points the player has in all: `SkillPointsFromLevel` + `SkillPointsFromKnowledge`.
- `Step { get; init; } -> ulong` — The server-world step of the read.
- `UnlockedNodes { get; init; } -> int` — How many nodes the player has unlocked (a node with levels counts once).

## ProgressionStatus — What kiln.progression can do on this build.
- `ProgressionStatus(bool Levels, bool Skills, bool SkillKnowledge, bool ExperienceEvents, bool Program, bool World, int TreeNodes, int KnowledgeEntries, int KnowledgePlusOne, int LevelCap, int SkillPointsPerLevel, int Pending, ulong Submitted, ulong Applied, ulong Failed, ulong ProgramUpdates, string Reason)`
- `Applied { get; init; } -> ulong` — Requests applied so far.
- `ExperienceEvents { get; init; } -> bool` — The game's experience-gained event is sent for `Progression.AddExperience`.
- `ExperienceGains { get; init; } -> bool` `0.2.41` — The game's XP gains are seen: `PlayerExperienceGainedEvent` is posted (capability `players.xp_gained`).
- `Failed { get; init; } -> ulong` — Requests that failed so far.
- `KnowledgeEntries { get; init; } -> int` — How many skill-point knowledge reward entries the game has.
- `KnowledgePlusOne { get; init; } -> int` — Of those, how many give +1 (a diagnostic count; `Progression.GiveSkillPoints` also uses larger rewards).
- `LevelCap { get; init; } -> int` — The game's player level cap.
- `Levels { get; init; } -> bool` — Levels and experience work.
- `Pending { get; init; } -> int` — Requests not applied yet.
- `Program { get; init; } -> bool` — Kiln's progression program runs.
- `ProgramUpdates { get; init; } -> ulong` — How many times the program ran.
- `Reason { get; init; } -> string` — Why something is off, in words.
- `SkillKnowledge { get; init; } -> bool` — Skill-point knowledge works (what `Progression.GiveSkillPoints` uses).
- `SkillPointsPerLevel { get; init; } -> int` — The skill points each level gives.
- `Skills { get; init; } -> bool` — The skill tree works.
- `Submitted { get; init; } -> ulong` — Requests submitted so far.
- `TreeNodes { get; init; } -> int` — How many nodes the skill tree has.
- `World { get; init; } -> bool` — The server world's singletons were found.

## RespawnAltar `0.2.61` — A Flame Altar picked as the world's preferred spawn altar (`Players.PreferredRespawnAltar`).
- `RespawnAltar(Guid BaseId, EntityId Altar, WorldPosition? Position)`
- `Altar { get; init; } -> EntityId` — The altar entity in the server world now; `EntityId.None` when no loaded altar carries that base id (its area is not...
- `BaseId { get; init; } -> Guid` — The stable identifier of the base.
- `DisplayName { get; } -> string` — In words, never null or empty: "Flame Altar", or "Flame Altar (not in the world now)".
- `InWorld { get; } -> bool` — True when the altar is in the server world now (`RespawnAltar.Altar` is set).
- `Position { get; init; } -> WorldPosition?` — Where the altar stands; null when it is not in the world now.

## RespawnChoiceResult `0.2.61` — Outcome of `Players.SetRespawnAltar`.
- `RespawnChoiceResult(bool Ok, RespawnAltar? Current, string? Reason)`
- `Current { get; init; } -> RespawnAltar?` — The world's preferred spawn altar as read last; null when none is set or it could not be read.
- `DisplayName { get; } -> string` — In words, never null or empty: "Respawn altar set", "Respawn altar change unconfirmed" or "Respawn altar not set".
- `Ok { get; init; } -> bool` — True when the world's preferred spawn altar is the requested altar now (read back after the write, or it already was).
- `Reason { get; init; } -> string?` — Why it was refused or is not confirmed; null when `Ok`.
- `Uncertain { get; init; } -> bool` — True when the write was asked for but its effect could not be confirmed (the world changed, another change replaced...

## RespawnKind `0.2.56` — What kind of respawn point a player has (the game's `keen::ecs::PlayerSpawnType`, mapped by name).
enum: StartLocation, SavePoint, Base, NoRespawn

## RespawnPoint `0.2.56` — Where a player respawns (`Players.RespawnPointOf`).
- `RespawnPoint(RespawnKind Kind, uint SceneId, EntityId SpawnPoint, WorldPosition Position)`
- `DisplayName { get; } -> string` — The respawn point's kind in words, never null or empty: "Start location", "Save point", "Base", "No respawn".
- `IsDefault { get; } -> bool` — True when the player has no respawn point of their own and returns to the start location.
- `Kind { get; init; } -> RespawnKind` — The spawn point's kind, as the game marks it.
- `Position { get; init; } -> WorldPosition` — Where the spawn point stands.
- `SceneId { get; init; } -> uint` — The respawn point's scene id as the player record holds it (0: none set, the start location).
- `SpawnPoint { get; init; } -> EntityId` — The spawn point entity (it has the game's `PlayerSpawnPoint`): `Teleport.ToSpawnPoint` lands on its pads as a...

## SendRange `1.0.0` — How far the game sends a player things now (`Players.SendRangeOf`).
- `SendRange()`
- `SendRange(float Factor, bool Resending, float NearMetres, float FarMetres)`
- `Cut { get; } -> bool` — The game has cut the range: their game was not keeping up, and things further off are missing for them.
- `Factor { get; init; } -> float` — The game's send factor for the player, 0.1 to 1: it scales how far from them things are sent.
- `FarMetres { get; init; } -> float` — The same for the things the game sends from further off.
- `NearMetres { get; init; } -> float` — Metres from the player within which near things are sent now; 0 when the game's distance is not known on this build.
- `Resending { get; init; } -> bool` — A `Players.ResendWorld` runs for the player; `SendRange.Factor` is the one from before it.

## SkillBuildCheck `0.2.39` — What `Progression.CheckBuild` found: the build can be restored (`SkillBuildCheck.Ok`, with an `SkillBuildCheck.Order`), or the first reason it cannot.
- `SkillBuildCheck(EntityId Player, SkillBuildProblem Problem, uint Node, int Level, int CurrentLevel, int MaxLevel, int PointsNeeded, int PointsHave, IReadOnlyList<uint> Order, string Reason)`
- `AssumedReset { get; init; } -> bool` `0.2.60` — True when this answer is for an empty tree (`Progression.CheckBuildAfterReset`): `SkillBuildCheck.Order` is what to...
- `CurrentLevel { get; init; } -> int` — NeedsReset: the player's level of `Node` now.
- `DisplayName { get; } -> string` — The problem node's name, as `SkillBuildCheck.NodeDisplayName`, or "Skill build" when no node is named.
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `SkillBuildCheck.DisplayName` comes from.
- `Level { get; init; } -> int` — The build's level of `Node` (NeedsReset: 0 when the build lacks it).
- `MaxLevel { get; init; } -> int` — BadLevel: the node's highest level (0: a plain node, level 1 only).
- `Node { get; init; } -> uint` — The node the problem is about; 0 when none.
- `NodeDisplayName { get; } -> string` — The name players see for `SkillBuildCheck.Node`; never null ("" when the problem names no node).
- `Ok { get; } -> bool` — The build can be restored with `SkillBuildCheck.Order`.
- `Order { get; init; } -> IReadOnlyList<uint>` — When `SkillBuildCheck.Ok`: one node id per `Progression.Unlock` call (a node with levels once per level), in an...
- `Player { get; init; } -> EntityId` — The player checked.
- `PointsHave { get; init; } -> int` — The player's skill points in all; 0 when the check stopped before the points.
- `PointsNeeded { get; init; } -> int` — The points the player's spent points reach once the order ran (what they spent now plus each step's price under the...
- `Problem { get; init; } -> SkillBuildProblem` — The first reason the build cannot be restored; `SkillBuildProblem.None` when it can.
- `Reason { get; init; } -> string` — The problem in words; empty when `SkillBuildCheck.Ok`.

## SkillBuildNode `0.2.39` — One node of a skill build: the node and the level the build has it at.
- `SkillBuildNode()`
- `SkillBuildNode(uint Id, int Level)`
- `DisplayName { get; } -> string` — The name players see for the node, as `SkillNode.DisplayName`; never null or empty.
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `SkillBuildNode.DisplayName` comes from.
- `Id { get; init; } -> uint` — The node's id (`SkillNode.Id`).
- `Level { get; init; } -> int` — 1 for a plain node; 1..`SkillNode.MaxLevel` for a node with levels.

## SkillBuildProblem `0.2.39` — Why a build cannot be restored with `Progression.Unlock` (`SkillBuildCheck.Problem`).
enum: None, NotAPlayer, Unavailable, UnknownNode, DuplicateNode, BadLevel, ShadowNode, NeedsReset, NotConnected, NotEnoughPoints, ListFull

## SkillNode — One node of the game's skill tree.
- `SkillNode()`
- `SkillNode(uint Id, SkillNodeType Type, int Cost, int MaxLevel, int LevelIndex, int ClassAlignment, uint ActiveSkillItem, int Incoming, int Outgoing, int Index, float UiX, float UiY)`
- `ActiveSkillItem { get; init; } -> uint` — ItemId of the ability item the node unlocks (0: none).
- `ClassAlignment { get; init; } -> int` — The class the node belongs to, as the game's ClassType: 0 Warrior, 1 Mage, 2 Ranger, 3 Neutral.
- `Cost { get; init; } -> int` — Skill points (per level for nodes with levels).
- `DisplayName { get; } -> string` `0.2.32` — The name players see for the node, never null or empty (since 0.2.0-dev.31.35): the game's text of its name (in the...
- `DisplayNameIn(string? language) -> string` `0.2.32` — The node's name in `language` ("de-de"; null or "" for the game's text language), as `SkillNode.DisplayName`.
- `DisplayNameSource { get; } -> DisplayNameSource` `0.2.32` — Where `SkillNode.DisplayName` comes from.
- `Id { get; init; } -> uint` — The node's id (the game's SkillNodeId, an FNV-1a hash of its editor GUID).
- `Incoming { get; init; } -> int` — How many links lead into the node.
- `Index { get; init; } -> int` — The node's position in the skill tree resource.
- `LevelIndex { get; init; } -> int` — The node's level index in the game's skill tree data.
- `MaxLevel { get; init; } -> int` — 0: one unlock; else levels 1..MaxLevel.
- `Outgoing { get; init; } -> int` — How many links lead out of the node.
- `Type { get; init; } -> SkillNodeType` — What kind of node it is.
- `UiX { get; init; } -> float` — The node's x position in the game's skill tree screen.
- `UiY { get; init; } -> float` — The node's y position in the game's skill tree screen.

## SkillNodeType — The game's skill node types.
enum: Root, Attribute, ActiveSkill, PassiveSkill

## UnlockedSkillNode — A node a player has unlocked.
- `UnlockedSkillNode()`
- `UnlockedSkillNode(uint Id, int Level, int MaxLevel, int Cost)`
- `Cost { get; init; } -> int` — What the node costs now, in skill points.
- `DisplayName { get; } -> string` `0.2.32` — The name players see for the node, as `SkillNode.DisplayName`.
- `DisplayNameSource { get; } -> DisplayNameSource` `0.2.32` — Where `UnlockedSkillNode.DisplayName` comes from.
- `Id { get; init; } -> uint` — The node's id (see `SkillNode.Id`).
- `Level { get; init; } -> int` — The node's level: 1 for a plain node, up to `MaxLevel` for a node with levels.
- `MaxLevel { get; init; } -> int` — The node's highest level (0: a node with one unlock).
