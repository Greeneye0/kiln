# Players (Kiln.Players): part 1 of 2

## AimTarget `0.2.56` — The point a player aims at for combat (`Players.AimPoint`) or placement (`Players.GroundAimPoint`).
- `AimTarget(WorldPosition Position, AimTargetKind Kind, double Distance, PlayerAim Aim, WorldPosition From)`
- `Aim { get; init; } -> PlayerAim` — The camera the point was found from (`PlayerStates.AimOf`).
- `DisplayName { get; } -> string` — The point in words, never null or empty: what it is and how far, e.g. "Surface, 12.1 m away".
- `Distance { get; init; } -> double` — Metres from the player's chest (1.5 m above where the player stands) to `Position`.
- `Entity { get; init; } -> EntityId` — The creature or other player selected by `Players.AimPoint` for a body hit or a ring on that body.
- `EntityFeet { get; init; } -> WorldPosition?` — Where `AimTarget.Entity` stands (its origin: its feet, or for a flying creature its body); null without one.
- `EntityHit { get; init; } -> WorldPosition?` — Where the view ray met `AimTarget.Entity`'s body (its hit shape, about); null without one.
- `From { get; init; } -> WorldPosition` — The player's chest: where the ray was measured from.
- `Kind { get; init; } -> AimTargetKind` — The aim is on a surface, the ground, a ground ring or an entity, or ends in the air.
- `OnGround { get; } -> bool` — True when the point is on something: a surface the ray met, the ground below its end, the ground ring or a creature...
- `Position { get; init; } -> WorldPosition` — The point, in world metres.
- `YawDegrees { get; } -> float` — The heading from the player to the point, in degrees about +Y (0 = +Z, 90 = +X, 0..360), counted as...

## AimTargetKind `0.2.56` — What `Players.AimPoint` or `Players.GroundAimPoint` found along a player's view.
enum: Surface, Ground, Air, Reticle, Entity

## AttributeRow `0.2.56` — One row of the game's Attributes screen (`PlayerAttributeSheet`).
- `AttributeRow()`
- `AttributeRow(string Key, string Label, double Value, AttributeFormat Format, AttributeId Attribute, string Field, AttributeTab Tab, bool IsKnown)`
- `Attribute { get; init; } -> AttributeId` — The attribute behind the row; `AttributeId.None` for a row the screen computes.
- `DisplayValue { get; } -> string` — The value as the screen shows it ("+25%", "0.5 s", "4:00 min", "8 m/s"); "?" when not known.
- `Field { get; init; } -> string` — The keen::ecs::NetworkPlayerAttributes field it comes from; "" for a row that is not in it.
- `Format { get; init; } -> AttributeFormat` — How the screen shows it.
- `IsKnown { get; init; } -> bool` — False when the row could not be read here: a field this game build lacks, or Block on a joined client (Block is not...
- `Key { get; init; } -> string` — The row's name in `PlayerAttributeSheet` ("CritChanceMelee").
- `Label { get; init; } -> string` — The name players see, never null or empty: the attribute's display name (the game's screen label, in its text...
- `Tab { get; init; } -> AttributeTab` — The screen's tab.
- `Value { get; init; } -> double` — The number: the screen's value in game units (points, a factor, seconds, m/s); NaN when `IsKnown` is false.

## AttributeTab `0.2.56` — The tabs of the game's Attributes screen, and where a `AttributeRow` sits.
enum: Overview, Basics, Damage, Protection, Other

## AttributeValue `0.2.56` — One attribute of an entity as the game holds it now (`AttributeValues.Read`, `Player.Attribute`).
- `AttributeValue()`
- `AttributeValue(AttributeId Attribute, double Value, AttributeValueType Type, uint Bits, AttributeId Group, int Slot)`
- `Attribute { get; init; } -> AttributeId` — The attribute.
- `Bits { get; init; } -> uint` — The slot's four bytes as the game holds them.
- `DisplayValue { get; } -> string` — The value as the game's Attributes screen shows it ("+25%", "0.5 s", "8 m/s"; `AttributeId.DisplayValue`).
- `Group { get; init; } -> AttributeId` — The attribute's group root (its component's rootId).
- `Slot { get; init; } -> int` — Its slot in the group's component.
- `Type { get; init; } -> AttributeValueType` — How the game stores it.
- `Value { get; init; } -> double` — The value: the slot after the game's formulas, so gear, skills, buffs and the Flame level are in it.

## AttributeValues `0.2.56` — Any of the game's attributes (`GameAttributes`, all 307) of any entity, players and creatures alike, read through the game's own attribute registry: the effective...
- `static Available { get; } -> bool` — True when reads work here now: kiln.attributes is loaded and a server world has read the game's attribute groups...
- `static Read(EntityId entity, AttributeId attribute) -> AttributeValue?` — One attribute of an entity now; null when the entity does not carry the attribute's group (a creature without mana...
- `static ReadMany(EntityId entity, ReadOnlySpan<AttributeId> attributes) -> AttributeValue?[]` — Several attributes of one entity in one call: one entry per id, null where `AttributeValues.Read` would give null or...
- `static ReadMany(EntityId entity, ReadOnlySpan<AttributeId> attributes, Span<AttributeValue?> into) -> int` — `AttributeValues.ReadMany` into `into`: entry i for attribute i, null where it could not be read.
- `static Status { get; } -> AttributeValuesStatus` — What kiln.attributes says about itself.

## AttributeValuesStatus `0.2.56` — What kiln.attributes says about itself (`AttributeValues.Status`).
- `AttributeValuesStatus(bool Ready, int Groups, int Attributes, string Detail)`
- `Attributes { get; init; } -> int` — Attributes in them (307 on game build 27234833).
- `Detail { get; init; } -> string` — Why not ready; "" when ready.
- `Groups { get; init; } -> int` — Attribute groups read from the game.
- `Ready { get; init; } -> bool` — Reads work: the game's attribute groups were read and its registry answers.

## BanEntry `0.2.2` — One entry of Kiln's ban list.
- `BanEntry(ulong SteamId, ulong AccountId, string Name, string Reason, string By, DateTimeOffset Since, DateTimeOffset? Until)`
- `AccountId { get; init; } -> ulong` — The game's account id (the player record's, what `Player.AccountId` says); 0 when unknown.
- `By { get; init; } -> string` — Who banned: a mod id, a player's name, "console".
- `IsActive(DateTimeOffset now) -> bool` — True while the ban holds at `now`.
- `Matches(ulong steamId, ulong accountId) -> bool` — True when the ban names this Steam id or this account id (0 matches nothing).
- `Name { get; init; } -> string` — The player's name when banned (for the list only; names do not identify).
- `Reason { get; init; } -> string` — What the player is told.
- `Since { get; init; } -> DateTimeOffset` — When.
- `SteamId { get; init; } -> ulong` — SteamID64; 0 when the ban names only an account id.
- `Until { get; init; } -> DateTimeOffset?` — When it ends by itself; null: until unbanned.

## Bans `0.2.2` — Kiln's ban list: players refused when they connect, by Steam id or game account id.
- `static Add(PlayerRef player, string reason, TimeSpan? duration = null) -> BanEntry` — Bans a player (online or not).
- `static Add(ulong steamId, string reason, TimeSpan? duration = null) -> BanEntry` — Bans a Steam id (a player who is not here).
- `static All { get; } -> IReadOnlyList<BanEntry>` — The entries that hold now (ended ones are dropped).
- `static Find(ulong steamOrAccountId) -> BanEntry?` — The entry that holds now for this Steam id or account id, or null.
- `static Remove(ulong steamOrAccountId) -> bool` — Removes every entry that names this Steam id or account id.

## BodyFooting `0.2.80` — What carries a body right now, by the game's own actor flags: a creature, an NPC or a player (`Creatures.FootingOf`).
enum: Unknown, Standing, InAir, Swimming

## ExperienceSource — Where experience came from (the game's ExperienceSourceType; the client's "+XP" line may show it).
enum: None, Exploration, Lore, Quest, Combat, Mining, ItemSetCompleted

## JumpSelectingHandler `0.2.35` — A synchronous game-job-thread handler, in both server and prediction worlds (both on a host).
- `Invoke(ref JumpSelection jump) -> void`

## JumpSelection `0.2.35` — A copied jump candidate, valid for the synchronous handler: only `JumpSelection.Chosen` is writable.
- `Chosen { get; set; } -> JumpType` — The previous handler's accepted choice; set to any defined `JumpType`.
- `Entity { get; } -> EntityId` — The current player entity; None when the engine reports none.
- `Original { get; } -> JumpType` — The game's original candidate (the same for every handler).
- `World { get; } -> JumpWorld` — Authority or client prediction, not the process side.

## JumpType `0.2.35` — Jump choices, NOT `PlayerStateId` values.
enum: Invalid, Default, DoubleDefault, DoubleSprint, DoubleMountain, Sprint, DefaultSubmerged, StruggleSubmerged, Glider, HookSwingEnter, HookSwingDefaultExit, HookSwingSprintExit, LadderClimbing, FreeClimbing, Mountain, Slide, Attack, Airwolf, NpcMovement, JumpPad

## JumpWorld `0.2.35` — The world making a jump choice; a host runs both.
enum: Server, Prediction

## KickResult `0.2.2` — The answer to `Players.Kick`: whether the player's connection was refused.
- `Name { get; } -> string` — The player's name when known; "" otherwise.
- `Ok { get; } -> bool` — True when the player was refused: the game's login failure went out, or the player's game left on Kiln's refusal...
- `Player { get; } -> PlayerRef` — The player that was kicked (or was to be).
- `Reason { get; } -> string?` — Why not; null when `KickResult.Ok`.

## NearbyEnemy `1.0.0` — An enemy near a player (`PlayerStates.EnemiesNear`).
- `NearbyEnemy()`
- `NearbyEnemy(EntityId Entity, WorldPosition Position, double Distance)`
- `Distance { get; init; } -> double` — Metres from the player to it, in a straight line.
- `Entity { get; init; } -> EntityId` — The creature.
- `Position { get; init; } -> WorldPosition` — Where it stands, in metres.

## Player — A player as kiln.players saw them at the last server-world step.
- `AccountId { get; init; } -> ulong` — The game's account id for the player; 0 when unknown.
- `Aim { get; } -> PlayerAim?` `0.2.2` — Where the player's camera is and where it looks (`PlayerStates.AimOf`); null before the player's client sent a camera.
- `Attribute(AttributeId attribute) -> AttributeValue?` `0.2.56` — One of the game's attributes of this player now, after the game's formulas: gear, skills, buffs, food and the Flame...
- `Attributes() -> PlayerAttributeSheet?` `0.2.56` — Everything the game's Attributes screen shows for this player (`PlayerAttributeSheet`): the left panel and the...
- `Buffs { get; } -> IReadOnlyList<PlayerBuff>` — The buffs on the player.
- `Can(PlayerPermissions p) -> bool` — True when the player's user group has every right in `p` (see `Player.PermissionsKnown`).
- `CharacterId { get; } -> Guid` — The game's id of the character this player plays (`keen::CharacterId`: a GUID in the header of `character<N>.ksd`...
- `Check(PlayerStateId state) -> bool?` — True or false, or null when this state cannot be read here.
- `CurrentAction { get; } -> PlayerAction?` — The action the player runs now: null when none.
- `EndUpdraft() -> bool` `1.0.0` — Ends the updraft lifting this player (`PlayerStates.EndUpdraft`).
- `EnemiesNear(double reach = 20) -> IReadOnlyList<NearbyEnemy>?` `1.0.0` — The enemies near this player, nearest first (`PlayerStates.EnemiesNear`).
- `EnemiesNearby { get; } -> bool?` `1.0.0` — Whether an enemy is within `PlayerStates.EnemiesNearbyReach` metres of the player, asleep or awake...
- `Entity { get; init; } -> EntityId` — The player's entity (1..16 on this build: slot + 1).
- `Equipment { get; } -> PlayerEquipment?` — What the player wears and holds.
- `static explicit operator PlayerRef(Player player) -> PlayerRef` — This player as a `PlayerRef`: the Steam id, the character id and, while the player is in game, the session entity...
- `GearVisibility { get; } -> PlayerGearVisibility?` `0.2.58` — Current per-slot gear visibility read from `PlayerState.playerStateMask`; null when unreadable.
- `GetActionHoldAvailability(PlayerActions actions) -> PlayerActionHoldAvailability` `0.2.58` — Checks the requested actions for this connection in server Pre or Post.
- `Handle { get; init; } -> uint` — The game's connection handle (slot | generation \<\< 6); 0 when unknown.
- `Health { get; } -> int?` — The player's health; null when it cannot be read (`Player.Snapshot`).
- `HealthMax { get; } -> int?` — The player's maximum health; null when it cannot be read.
- `HeldItem { get; } -> PlayerItem` — The item in hand.
- `HideGear(PlayerGearSlots slots) -> Task<PlayerGearVisibilityResult>` `0.2.58` — Hides all gear slots in `slots` for this live player session.
- `HoldActions(PlayerActions actions) -> PlayerActionHold` `0.2.58` — Holds all requested actions before the game consumes them, letting already-running actions finish.
- `HoldActionsWith(PlayerActions actions, PlayerActionHoldOptions? options = null) -> PlayerActionHold` `1.0.0` — Holds all requested actions with options controlling already-running actions (`PlayerActionHoldInProgress.LetFinish`...
- `InGame { get; } -> bool` — The player is logged in: `Player.State` is `PlayerState.InGame`.
- `InUpdraft { get; } -> bool` `1.0.0` — `PlayerStates.InUpdraft` of this player.
- `Is(PlayerStateId state) -> bool` — True when the player is in this state; false when not, or when it cannot be read (see `Player.Check`).
- `IsAdmin { get; init; } -> bool` — The game's own admin bit (it gates the admin client's actions).
- `IsAdminKnown { get; init; } -> bool` — True when `Player.IsAdmin` was read from the game.
- `IsAirborne { get; } -> bool` — The player is in the air: not on the ground, and not climbing, swimming or hanging from a hook...
- `IsAttacking { get; } -> bool` — The player runs an action that swings or fires a weapon (`PlayerStateId.Attacking`).
- `IsBlocking { get; } -> bool` — The player is holding a block (`PlayerStateId.Blocking`).
- `IsCasting { get; } -> bool` — The player runs an action that uses a spell, or a wand's own attack (`PlayerStateId.Casting`).
- `IsClimbing { get; } -> bool` — The player is climbing (`PlayerStateId.Climbing`).
- `IsCrouching { get; } -> bool` — The player is crouching, in the game's sneak mode (`PlayerStateId.Sneaking`).
- `IsDead { get; } -> bool` — The player is dead (`PlayerStateId.Dead`).
- `IsDiving { get; } -> bool` — The player is diving (`PlayerStateId.Diving`).
- `IsDodging { get; } -> bool` — The player is in a dodge (`PlayerStateId.Dodging`).
- `IsFalling { get; } -> bool` — The player is falling (`PlayerStateId.LocomotionFalling`).
- `IsGliding { get; } -> bool` — The player is gliding (`PlayerStateId.Gliding`).
- `IsGrappling { get; } -> bool` — The player hangs from a grappling hook (`PlayerStateId.Grappling`).
- `IsGrounded { get; } -> bool` — The player is on the ground (`PlayerStateId.Grounded`).
- `IsInBase { get; } -> bool` — The player is inside a flame altar's build zone (`PlayerStateId.InBase`).
- `IsInCombat { get; } -> bool` — The player is in combat (`PlayerStateId.InCombat`): from the first attack of an enemy that is after them until no...
- `IsInGameplay { get; init; } -> bool` `0.2.45` — The player's game finished loading and plays (the game's own ready flag, read at the last server-world step).
- `IsInGameplayKnown { get; init; } -> bool` `0.2.45` — True when `Player.IsInGameplay` was read for this player at the last scan: an in-game player of the game's records...
- `IsInShroud { get; } -> bool` — The player stands in the Shroud (`PlayerStateId.InShroud`).
- `IsJumping { get; } -> bool` — The player is rising from a jump (`PlayerStateId.Jumping`).
- `IsSitting { get; } -> bool` — The player is sitting on a seat (`PlayerStateId.Sitting`).
- `IsSleeping { get; } -> bool` — The player is sleeping (`PlayerStateId.Sleeping`).
- `IsSprinting { get; } -> bool` — The player is sprinting (`PlayerStateId.Sprinting`).
- `IsSwimming { get; } -> bool` — The player is swimming (`PlayerStateId.Swimming`).
- `IsUnderwater { get; } -> bool` — The player is underwater (`PlayerStateId.Underwater`).
- `IsUsingItem { get; } -> bool` — The player runs an action with a used item that is not a weapon (`PlayerStateId.UsingItem`).
- `JoinedStep { get; init; } -> ulong` — Server-world step when Kiln saw the join; 0 if they were in game before Kiln watched.
- `Mana { get; } -> int?` — The player's mana; null when it cannot be read.
- `ManaMax { get; } -> int?` — The player's maximum mana; null when it cannot be read.
- `Name { get; init; } -> string` — The platform name (what the chat and the game log show).
- `Permissions { get; init; } -> PlayerPermissions` — The user group's rights; `PlayerPermissions.None` when unknown (see `Player.PermissionsKnown`).
- `PermissionsKnown { get; init; } -> bool` — True when `Player.Permissions` was read from the game's player record.
- `Position { get; init; } -> WorldPosition?` — Where the player stands (metres), as of the last step; null when unknown.
- `Progression { get; } -> PlayerProgression` — Level, experience, skill tree and skill points of this player (kiln.progression).
- `ReleaseGear(PlayerGearSlots slots) -> bool` `0.2.62` — Hands gear slots back to this player's own Hide settings and stops restoring them on join (see...
- `SetGearVisibility(PlayerGearSlots slots, PlayerGearSlots hidden) -> Task<PlayerGearVisibilityResult>` `0.2.58` — Atomically updates the specified gear slots for this live player session (see `PlayerStates.SetGearVisibility`).
- `SetGearVisibility(PlayerGearSlots slots, bool hidden) -> Task<PlayerGearVisibilityResult>` `0.2.58` — Hides or shows the specified gear slots for this live player session (see `PlayerStates.SetGearVisibility`).
- `ShowGear(PlayerGearSlots slots) -> Task<PlayerGearVisibilityResult>` `0.2.58` — Shows all gear slots in `slots` for this live player session.
- `ShroudTimeLeft { get; } -> TimeSpan?` — The Shroud timer the game shows.
- `Slot { get; init; } -> int` — The game's player slot (0..15).
- `Snapshot() -> PlayerSnapshot?` — Everything at once, one read: states, action, health and the rest.
- `Stamina { get; } -> int?` — The player's stamina; null when it cannot be read.
- `StaminaMax { get; } -> int?` — The player's maximum stamina; null when it cannot be read.
- `State { get; init; } -> PlayerState` — Whether the player is joining, in game or leaving.
- `SteamId { get; init; } -> ulong` — SteamID64, from the game log; 0 when unknown.
- `UserGroupId { get; init; } -> uint` — The game's user-group id (raw); 0 when unknown.

## PlayerAction — The action a player runs: the game's action sequence and what started it.
- `PlayerAction(uint Sequence, string SequenceName, PlayerStateId Trigger, PlayerStateId Input, PlayerItem Item, PlayerItem Ammunition, PlayerItem CostItem, ulong Slot, EntityId Host, long TriggerTime, TimeSpan Played, TimeSpan Length)`
- `Ammunition { get; init; } -> PlayerItem` — The ammunition item it uses; none when it uses none.
- `CostItem { get; init; } -> PlayerItem` — The item the action costs; none when it costs none.
- `Host { get; init; } -> EntityId` — The entity of the interaction host (the thing the player interacts with); `EntityId.None` when there is none.
- `Input { get; init; } -> PlayerStateId` — The input behind it, when one: a state such as `PlayerStateId.InputQuickUse0`; `PlayerStateId.None` when none.
- `Item { get; init; } -> PlayerItem` — The item the action uses; `PlayerItem.IsNone` when none.
- `Length { get; init; } -> TimeSpan` — How long the sequence lasts.
- `Played { get; init; } -> TimeSpan` — How far the sequence has played.
- `Sequence { get; init; } -> uint` — The game's id of the action sequence: FNV-1a of the sequence GUID.
- `SequenceName { get; init; } -> string` — The game's name of the sequence ("UseItem_Food_Buff"); empty when it cannot be read.
- `Slot { get; init; } -> ulong` — The inventory slot the item comes from: the inventory entity in the low 32 bits, the slot index above them.
- `SlotIndex { get; } -> int` — The slot's index in that inventory.
- `SlotInventory { get; } -> EntityId` — The slot's inventory entity (0 = no slot).
- `Trigger { get; init; } -> PlayerStateId` — What started it: a state such as `PlayerStateId.ActionPrimary`.
- `TriggerTime { get; init; } -> long` — The game's time when the action started, in nanoseconds.

## PlayerActionEndedEvent — A player's action ended: it finished, was replaced or was canceled.
- `Action { get; } -> PlayerAction` — The action that ended.
- `Canceled { get; } -> bool` — A handler of `PlayerActionEvent` canceled it.
- `Duration { get; } -> TimeSpan` — Wall time it was seen running.
- `Player { get; } -> Player` — The player whose action ended.

## PlayerActionEvent — A player started an action: anything the game runs as an action sequence.
- `Action { get; } -> PlayerAction` — The action: its sequence, trigger, item and timing.
- `CanCancel { get; } -> bool` — False where a cancel has no effect: a joined client, or a build where the game's reset did not resolve.
- `Input { get; } -> PlayerStateId` — The input behind it, when one: `PlayerStateId.InputQuickUse0`, ...
- `Item { get; } -> PlayerItem` — The item it uses; `PlayerItem.IsNone` when none.
- `Player { get; } -> Player` — The player who started the action.
- `SequenceName { get; } -> string` — The game's name of what plays: "UseItem_Food_Buff", "Movement_Tool_HangGlider_Start".
- `Step { get; } -> ulong` — The world step the action was seen starting in.
- `Trigger { get; } -> PlayerStateId` — What started it: `PlayerStateId.ActionPrimary`, `PlayerStateId.ActionEvade`, `PlayerStateId.ActionGlider`, ...

## PlayerActionHold `0.2.58` — A hold owned by the mod that acquired it.
- `Actions { get; } -> PlayerActions` `1.0.0` — The actions this handle holds.
- `Dispose() -> void` — Releases this hold once.
- `InProgress { get; } -> PlayerActionHoldInProgress` `1.0.0` — Whether this handle lets already-running held actions finish or cuts them right away.
- `IsInstalled { get; } -> bool` — Whether this live hold is installed on the local game or confirmed by its current joined client.

## PlayerActionHoldAvailability `0.2.58` — The action gates available to a player and the actions held by any mod.
- `PlayerActionHoldAvailability()`
- `PlayerActionHoldAvailability(PlayerActions Available, PlayerActions Held, string Reason)`
- `Available { get; init; } -> PlayerActions` — The requested actions with a qualified hold gate for this connection.
- `Held { get; init; } -> PlayerActions` — The aggregate of actions currently held for this connection by any mod.
- `Reason { get; init; } -> string` — Why a requested gate is unavailable, or an empty string when every requested gate is available.

## PlayerActionHoldInProgress `1.0.0` — What a player action hold does when the player is already running one of the held actions.
enum: LetFinish, Cut

## PlayerActionHoldOptions `1.0.0` — Options for `Player.HoldActionsWith`.
- `InProgress { get; init; } -> PlayerActionHoldInProgress` — What to do when a held action is already running at acquisition.

## PlayerActions `0.2.58` — Player actions that Kiln can hold independently when their game gates are qualified.
enum: None, Movement, Glider, Dodge, Building, Attack `1.0.0`, Cast `1.0.0`, Block `1.0.0`, UseItem `1.0.0`, All `1.0.0`

## PlayerAim `0.2.2` — Where a player's camera is and where it looks, as the player's client last sent it.
- `PlayerAim(WorldPosition Origin, Vector3 Direction, Quaternion Rotation, float Distance, float FieldOfView, PlayerStateOrigin Source)`
- `At(double metres) -> WorldPosition` — The point `metres` along the view ray from the camera.
- `Direction { get; init; } -> Vector3` — Where the camera looks: a unit vector, `PlayerAim.Rotation` applied to (0, 0, 1), the game's forward axis.
- `Distance { get; init; } -> float` — The camera's distance setting (the third-person boom), metres.
- `FieldOfView { get; init; } -> float` — The vertical field of view, radians.
- `Origin { get; init; } -> WorldPosition` — The camera's position.
- `PitchDegrees { get; } -> float` — The look direction's pitch in degrees: positive up.
- `Rotation { get; init; } -> Quaternion` — The camera's orientation.
- `Source { get; init; } -> PlayerStateOrigin` — Server: read in the server world (any player); ClientPrediction: a joined client's own player.
- `YawDegrees { get; } -> float` — The look direction's heading about +Y in degrees, 0..360 (0 = +Z, 90 = +X), counted as `EntityTransform.YawDegrees`...

## PlayerAttributeSheet `0.2.56` — Everything the game's Attributes screen shows for a player, at one moment (`Player.Attributes`): every row of the left panel and of the Basics, Damage and Protection...
- `BackstabDamage { get; } -> AttributeRow` — Backstab damage, a factor.
- `Block { get; } -> AttributeRow` — Block: the Block attribute (what gear and perks add) on the server and a host; not known on a joined client.
- `BluntArmor { get; } -> AttributeRow` — Extra armour against blunt damage.
- `BluntDamage { get; } -> AttributeRow` — Blunt damage, a factor.
- `BluntResistance { get; } -> AttributeRow` — Blunt resistance: damage taken as a factor.
- `BodyHeat { get; } -> AttributeRow` — Body heat.
- `BodyHeatMax { get; } -> AttributeRow` — Maximum body heat.
- `BodyHeatRegen { get; } -> AttributeRow` — Body heat regeneration, per second.
- `BodyHeatRegenDelay { get; } -> AttributeRow` — Body heat regeneration delay, in milliseconds.
- `BowDamage { get; } -> AttributeRow` — Bow damage, a factor.
- `Comfort { get; } -> AttributeRow` — The comfort level (rested duration bonus).
- `Constitution { get; } -> AttributeRow` — Constitution: personal points plus the Flame blessing.
- `CritChance { get; } -> AttributeRow` — Critical strike chance with any weapon (capped at 75%).
- `CritChanceMagic { get; } -> AttributeRow` — Extra critical strike chance with wands and staves.
- `CritChanceMelee { get; } -> AttributeRow` — Extra critical strike chance with melee weapons.
- `CritChanceRanged { get; } -> AttributeRow` — Extra critical strike chance with bows.
- `CritDamage { get; } -> AttributeRow` — Critical strike damage (1.5 shows "150%").
- `CuttingArmor { get; } -> AttributeRow` — Extra armour against cutting damage.
- `CuttingDamage { get; } -> AttributeRow` — Cutting damage, a factor.
- `CuttingResistance { get; } -> AttributeRow` — Cutting resistance: damage taken as a factor.
- `DaggerDamage { get; } -> AttributeRow` — Dagger damage, a factor.
- `Damage { get; } -> AttributeRow` — The general damage factor (DamageMod; no row of its own on the screen).
- `DamageVsAncients { get; } -> AttributeRow` — Damage against the Ancients, a factor (sent, but the screen has no row for it).
- `DamageVsDrak { get; } -> AttributeRow` — Damage against the Drak, a factor.
- `DamageVsFell { get; } -> AttributeRow` — Damage against the Fell, a factor.
- `DamageVsFlying { get; } -> AttributeRow` — Damage against flying enemies, a factor.
- `DamageVsHollow { get; } -> AttributeRow` — Damage against the Hollow, a factor.
- `DamageVsMagical { get; } -> AttributeRow` — Damage against magical enemies, a factor.
- `DamageVsMelee { get; } -> AttributeRow` — Damage against melee enemies, a factor.
- `DamageVsRanged { get; } -> AttributeRow` — Damage against ranged enemies, a factor.
- `DamageVsScavenger { get; } -> AttributeRow` — Damage against Scavengers, a factor.
- `DamageVsVukah { get; } -> AttributeRow` — Damage against the Vukah, a factor.
- `DamageVsWildlife { get; } -> AttributeRow` — Damage against wildlife, a factor.
- `Dexterity { get; } -> AttributeRow` — Dexterity: personal points plus the Flame blessing.
- `Endurance { get; } -> AttributeRow` — Endurance: personal points plus the Flame blessing.
- `Experience { get; } -> AttributeRow` — Experience toward the next level.
- `ExperienceRequired { get; } -> AttributeRow` — Experience the next level needs.
- `Field(string name) -> double?` — Any field of keen::ecs::NetworkPlayerAttributes by the game's name (`"healthReg"`...
- `FieldNames { get; } -> IEnumerable<string>` — The names of the component's fields on this build (118 on game build 27234833).
- `FireArmor { get; } -> AttributeRow` — Extra armour against fire.
- `FireDamage { get; } -> AttributeRow` — Fire damage, a factor.
- `FireResistance { get; } -> AttributeRow` — Fire resistance: damage taken as a factor.
- `FrostBuildUp { get; } -> AttributeRow` — Frost build-up, how close hypothermia is (0 to 1; 1 is hypothermia): `1 - bodyHeat / bodyHeatMax`, computed the way...
- `FrostResistance { get; } -> AttributeRow` — Frost resistance.
- `FrostResistanceDuration { get; } -> AttributeRow` — Frost Resistance Duration: the seconds of cold left before hypothermia, computed as the game's screen computes it...
- `GreatswordDamage { get; } -> AttributeRow` — Greatsword damage, a factor.
- `Healing { get; } -> AttributeRow` — Healing, a factor.
- `Health { get; } -> AttributeRow` — Health.
- `HealthMax { get; } -> AttributeRow` — Maximum health.
- `HealthRegen { get; } -> AttributeRow` — Health regeneration: points every 5 seconds (Health_Recharge x HealthRechargeMod).
- `HealthRegenDelay { get; } -> AttributeRow` — Health regeneration delay, in milliseconds.
- `IceArmor { get; } -> AttributeRow` — Extra armour against ice.
- `IceDamage { get; } -> AttributeRow` — Ice damage, a factor.
- `IceResistance { get; } -> AttributeRow` — Ice resistance: damage taken as a factor.
- `Intelligence { get; } -> AttributeRow` — Intelligence: personal points plus the Flame blessing.
- `Level { get; } -> AttributeRow` — The level.
- `LifeLeech { get; } -> AttributeRow` — Life leech chance: the screen has the row's text, but the game never fills the field (always 0).
- `MagicalArmor { get; } -> AttributeRow` — Magical armour (points x the magical armour multiplier).
- `MagicalBlowthrough { get; } -> AttributeRow` — The share of magical damage that goes through armour.
- `MagicalResistance { get; } -> AttributeRow` — Magical resistance: damage taken as a factor.
- `MagicDamage { get; } -> AttributeRow` — Magic damage, a factor.
- `Mana { get; } -> AttributeRow` — Mana.
- `ManaCost { get; } -> AttributeRow` — Mana cost, a factor (0.9 shows "-10%").
- `ManaLeech { get; } -> AttributeRow` — Mana leech chance: never filled by the game (always 0).
- `ManaMax { get; } -> AttributeRow` — Maximum mana.
- `ManaRegen { get; } -> AttributeRow` — Mana regeneration: points every 5 seconds (Mana_Recharge; ManaRechargeMod is not on players, so it counts as 1).
- `ManaRegenDelay { get; } -> AttributeRow` — Mana regeneration delay, in milliseconds.
- `MeleeDamage { get; } -> AttributeRow` — Melee damage, a factor (1.25 shows "+25%").
- `MercilessDamage { get; } -> AttributeRow` — Merciless attack damage, a factor.
- `NormalSpeed { get; } -> AttributeRow` — Normal (running) speed, metres per second.
- `OneHandedDamage { get; } -> AttributeRow` — One-handed melee damage, a factor.
- `Origin { get; } -> PlayerStateOrigin` — Where it was read: `PlayerStateOrigin.Server` (a dedicated server or a host: the server's own component) or...
- `Oxygen { get; } -> AttributeRow` — Oxygen left, in seconds.
- `OxygenMax { get; } -> AttributeRow` — Maximum oxygen, in seconds.
- `OxygenMaxReduction { get; } -> AttributeRow` — What lowers the maximum oxygen, in seconds.
- `ParryPower { get; } -> AttributeRow` — Parry power.
- `PassageLevel { get; } -> AttributeRow` — Passage Level, the level of the Shroud the player can enter: the world's Flame level (the screen shows the Mother...
- `PhysicalArmor { get; } -> AttributeRow` — Physical armour (points x the physical armour multiplier).
- `PhysicalBlowthrough { get; } -> AttributeRow` — The share of physical damage that goes through armour.
- `PhysicalResistance { get; } -> AttributeRow` — Physical resistance: damage taken as a factor (0.8 shows "20%").
- `PiercingArmor { get; } -> AttributeRow` — Extra armour against piercing damage.
- `PiercingDamage { get; } -> AttributeRow` — Piercing damage, a factor.
- `PiercingResistance { get; } -> AttributeRow` — Piercing resistance: damage taken as a factor.
- `Player { get; } -> EntityId` — The player.
- `PoisonResistance { get; } -> AttributeRow` — Poison resistance: damage taken as a factor.
- `RangedDamage { get; } -> AttributeRow` — Ranged and dagger damage, a factor.
- `ReviveDuration { get; } -> AttributeRow` — How long reviving an ally takes, in seconds.
- `ReviveHealing { get; } -> AttributeRow` — The share of health a revived ally gets.
- `ReviveState { get; } -> AttributeRow` — The revive state (the game's ReviveState value; PlayerStateId.Revive* name them).
- `ReviveTime { get; } -> AttributeRow` — How long the running revive takes, in seconds.
- `ReviveTimeLeft { get; } -> AttributeRow` — How long the running revive has left, in seconds.
- `Row(AttributeId attribute) -> AttributeRow?` — The row of an attribute the screen shows (`sheet.Row(GameAttributes.CritChance_Adder_Melee)`); null when no row...
- `Row(string key) -> AttributeRow?` — A row by its key (a property's name: "CritChanceMelee"), any case; null for no such row.
- `Rows { get; } -> IReadOnlyList<AttributeRow>` — Every row, in the screen's order (tab by tab; `AttributeTab.Other` last).
- `RowsOf(AttributeTab tab) -> IEnumerable<AttributeRow>` — The rows of one tab, in the screen's order.
- `ShockArmor { get; } -> AttributeRow` — Extra armour against shock.
- `ShockDamage { get; } -> AttributeRow` — Shock damage, a factor.
- `ShockResistance { get; } -> AttributeRow` — Shock resistance: damage taken as a factor.
- `ShroudArmor { get; } -> AttributeRow` — Extra armour against the Shroud.
- `ShroudDamage { get; } -> AttributeRow` — Shroud damage, a factor.
- `ShroudResistance { get; } -> AttributeRow` — Shroud resistance: damage taken as a factor.
- `ShroudTime { get; } -> AttributeRow` — Time left in the Shroud, in seconds (the game's FogResistance).
- `ShroudTimeMax { get; } -> AttributeRow` — The longest time in the Shroud, in seconds.
- `ShroudTimeReduction { get; } -> AttributeRow` — What lowers the longest time in the Shroud, in seconds.
- `SkillshotDamage { get; } -> AttributeRow` — Skillshot damage, a factor.
- `SneakDamage { get; } -> AttributeRow` — Sneak attack damage, a factor.
- `SneakSpeed { get; } -> AttributeRow` — Sneak speed, metres per second.
- `SpecialAbility { get; } -> AttributeRow` — The special ability's charge.
- `SpecialAbilityMax { get; } -> AttributeRow` — The special ability's full charge.
- `Spirit { get; } -> AttributeRow` — Spirit: personal points plus the Flame blessing.
- `SprintSpeed { get; } -> AttributeRow` — Sprint speed, metres per second.
- `StaffDamage { get; } -> AttributeRow` — Staff damage, a factor.
- `Stamina { get; } -> AttributeRow` — Stamina.
- `StaminaLeech { get; } -> AttributeRow` — Stamina leech chance: never filled by the game (always 0).
- `StaminaMax { get; } -> AttributeRow` — Maximum stamina.
- `StaminaRegen { get; } -> AttributeRow` — Stamina regeneration: points every 5 seconds (Stamina_Recharge x StaminaRechargeMod).
- `StaminaRegenDelay { get; } -> AttributeRow` — Stamina regeneration delay, in milliseconds.
- `Strength { get; } -> AttributeRow` — Strength: personal points plus the Flame blessing.
- `SwimSpeed { get; } -> AttributeRow` — Swim speed, metres per second.
- `ThrowingDamage { get; } -> AttributeRow` — Throwing damage, a factor.
- `TwoHandedDamage { get; } -> AttributeRow` — Two-handed melee damage, a factor.
- `UnarmedDamage { get; } -> AttributeRow` — Unarmed damage, a factor.
- `WandDamage { get; } -> AttributeRow` — Wand damage, a factor.
- `WetDurationReduction { get; } -> AttributeRow` — Wet duration reduction, in seconds.

## PlayerAutoCollect `1.0.0` — A player's "auto-collect loose loot" option as the server applies it (`PlayerStates.AutoCollectOf`).
- `PlayerAutoCollect()`
- `PlayerAutoCollect(bool On, bool Held)`
- `DisplayName { get; } -> string` — A short English text: "Auto-collect: on", "Auto-collect: off (set by a mod)".
- `Held { get; init; } -> bool` — A mod decides it (`PlayerStates.SetAutoCollect`): the player's own menu option is not in effect.
- `On { get; init; } -> bool` — The server collects loose loot for this player.

## PlayerBannedEvent `0.2.2` — An entry was added to Kiln's ban list (`Bans.Add`).
- `Ban { get; } -> BanEntry` — The new entry.

## PlayerBuff — A buff on a player, or one an item gives.
- `PlayerBuff(uint Id, string Slot, TimeSpan? Remaining = null, int Level = 0)`
- `Buff { get; } -> BuffId` `0.2.56` — The buff as a typed handle (`BuffId`: its `BuffId.DisplayName`, the same id as `PlayerBuff.Id`).
- `DisplayName { get; } -> string` `0.2.32` — The name players see for the buff, never null or empty (since 0.2.0-dev.31.35): the game's text of its name (in the...
- `DisplayNameIn(string? language) -> string` `0.2.32` — The buff's name in `language` ("de-de"; null or "" for the game's text language), as `PlayerBuff.DisplayName`: a...
- `DisplayNameSource { get; } -> DisplayNameSource` `0.2.32` — Where `PlayerBuff.DisplayName` comes from.
- `Id { get; init; } -> uint` — The game's BuffTypeId (`GameBuffs.Ids.X`).
- `Is(string idText) -> bool` — True for this id, given as a number or as a `GameBuffs.X` constant ("0x..").
- `Is(uint id) -> bool` — True for this id.
- `IsIn(BuffSlots slots) -> bool` `0.2.56` — True when the buff sits in one of `slots` (`IsIn(BuffSlots.Debuff)`).
- `Level { get; init; } -> int` — Its level, when known.
- `Remaining { get; init; } -> TimeSpan?` — Time left, when known (only on a buff that is on a player).
- `Slot { get; init; } -> string` — The game's BuffSlotType name: "Food", "Buff", "Debuff", "Rested", "TerrainDebuff".

## PlayerCharacters — kiln.characters: the game's CharacterId of each connected player.
- `static AccountOf(Player p) -> ulong` — The account key the game files the character under (record +0x48, the world's `known_users` key).
- `static Available { get; } -> bool` — True when the CharacterId can be read on this build.
- `static IdOf(Player p) -> Guid` — The player's character id; `Guid.Empty` when unknown.
- `static Status { get; } -> PlayerCharactersStatus?` — Null when kiln.characters is not loaded.

## PlayerCharactersStatus — What kiln.characters can do on this build.
- `PlayerCharactersStatus(bool Resolved, bool Records, bool Simulated, ulong Scans, int Known, int RecordOffset)`
- `Known { get; init; } -> int` — How many slots have a character id in the snapshot.
- `RecordOffset { get; init; } -> int` — The record offset of the character id.
- `Records { get; init; } -> bool` — kiln.players gave the player records at the last scan.
- `Resolved { get; init; } -> bool` — The record offset of the character id was found on this build.
- `Scans { get; init; } -> ulong` — How many scans were done.
- `Simulated { get; init; } -> bool` — The lab simulation is on (`KILN_CHARACTERS_SIMULATE`).

## PlayerClientActionEvent — A client sent a versioned action: anything the game's menus and input send as a command, named by the game's own field.
- `Action { get; } -> PlayerClientActionInfo` — Which action it is: its number, the game's field name and the size of its struct.
- `CanCancel { get; } -> bool` — True: Kiln holds the action and the game has not run it; a cancel stops it.
- `DecisionId { get; } -> DecisionId` `0.2.4` — The decision this held action is part of when a typed equipment handler decides it as well (`PlayerEquippingEvent`...
- `Name { get; } -> string` — The game's field name: "changeEquipmentAction".
- `Payload { get; } -> byte[]` — The action's struct as the client sent it (layout: the game's reflection of the field's type).
- `Player { get; } -> Player` — The player whose client sent the action.
- `Version { get; } -> uint` — The action's version number as the client sent it.

## PlayerClientActionInfo — An action a client can send.
- `PlayerClientActionInfo(int Index, string Name, int Bytes, bool CanCancel)`
- `Bytes { get; init; } -> int` — The size of its struct.
- `CanCancel { get; init; } -> bool` — A `PlayerClientActionEvent` for it can be canceled on this build: Kiln holds it for the handlers before the game's...
- `Index { get; init; } -> int` — Its number on this build.
- `Name { get; init; } -> string` — The game's field name: "changeEquipmentAction".

## PlayerConsumedEvent — A consumable was really used: the stack in its slot went down during the use.
- `Buffs { get; } -> IReadOnlyList<PlayerBuff>` — Buffs the item gives.
- `Item { get; } -> PlayerItem` — The item that was used.
- `Kind { get; } -> PlayerConsumeKind` — What the consumable is, by the game's sequence for it.
- `Left { get; } -> int` — What is left in the slot.
- `Player { get; } -> Player` — The player who used the consumable.

## PlayerConsumeEvent — A player started eating, drinking or using another consumable.
- `Buffs { get; } -> IReadOnlyList<PlayerBuff>` — Buffs the item gives (its applied buff).
- `IsDrink { get; } -> bool` — The consumable is a drink (`PlayerConsumeEvent.Kind` is `PlayerConsumeKind.Drink`).
- `IsFood { get; } -> bool` — The consumable is food (`PlayerConsumeEvent.Kind` is `PlayerConsumeKind.Food`).
- `Kind { get; } -> PlayerConsumeKind` — What the consumable is, by the game's sequence for it.

## PlayerConsumeKind — What a consumable does, by the game's own sequence for it.
enum: Other, Food, Drink, Potion, Bandage, Scroll

## PlayerEnemiesNearbyEvent `1.0.0` — Enemies came near a player, or the last one is gone (`Player.EnemiesNearby`).
- `Enemies { get; } -> IReadOnlyList<NearbyEnemy>` — The enemies near the player at this look, nearest first; empty when there are none any more.
- `Nearby { get; } -> bool` — True: there are enemies near the player now.
- `Player { get; } -> Player` — The player.

## PlayerEquipment — What a player wears and holds at one moment.
- `Held { get; } -> PlayerItem` — What is in the player's hand: what the running action uses, else the selected action bar slot.
- `HotbarIndex { get; } -> int` — The selected action bar slot; -1 unknown.
- `this[PlayerEquipSlot slot] { get; } -> PlayerItem` — The item in a slot; `PlayerItem.IsNone` when empty.

## PlayerEquipmentChangedEvent — Something changed in a player's equipment: seen within 4 steps.
- `Before { get; } -> PlayerItem` — The item in the slot before; `PlayerItem.IsNone` when it was empty.
- `Equipped { get; } -> bool` — The slot holds an item now (`PlayerEquipmentChangedEvent.Now` is not none).
- `Now { get; } -> PlayerItem` — The item in the slot now; `PlayerItem.IsNone` when it is empty.
- `Player { get; } -> Player` — The player whose equipment changed.
- `Slot { get; } -> PlayerEquipSlot` — The slot that changed.

## PlayerEquipSlot — A slot of a player's equipment, named as the game's SlotSelection.equipment fields.
enum: VanityHead, VanityUpperBody, VanityArms, VanityLowerBody, VanityFeet, ArmourHead, ArmourUpperBody, ArmourArms, ArmourLowerBody, ArmourFeet, Ring0, Ring1, RangedWeapon, Shield, Arrow, Spell, FishingBait, HookShot, Glider, Backpack

## PlayerEvent — A join or leave seen by kiln.players.
- `PlayerEvent(ulong Sequence, bool Joined, ulong Step, Player Player)`
- `Joined { get; init; } -> bool` — True for a join, false for a leave.
- `Player { get; init; } -> Player` — The player, as they were at that moment.
- `Sequence { get; init; } -> ulong` — kiln.players' running event number.
- `Step { get; init; } -> ulong` — The server-world step the event was seen in.

## PlayerExperienceGainedEvent `0.2.41` — The game announced XP for a player: its own XP-gained event, which every source sends (knowledge such as lore and exploration, quests, combat, mining, item sets, and...
- `Amount { get; } -> uint` — The XP the game announced.
- `Entity { get; } -> EntityId` — The player's entity.
- `Player { get; } -> Player?` — The player (null if they left in the meantime).
- `QuestEntryId { get; } -> uint` — The journal quest this XP rewards: its entry id (`JournalQuest.EntryId`, the knowledge id the game marks as...
- `Source { get; } -> ExperienceSource` — What it was for, as the game says (the label the HUD shows).
- `Step { get; } -> ulong` — The server-world step it was seen in.
- `Withheld { get; } -> bool` — True: a quest reward `KnowledgeScope.WithholdExperience` kept from being paid (its...

## PlayerGearSlots `0.2.58` — The five armour visibility slots controlled by the game's per-character gear hide flags.
enum: None, Helmet, UpperBody, LowerBody, Feet, Gloves, All

## PlayerGearVisibility `0.2.58` — Immutable snapshot of a player's per-slot gear visibility read from `PlayerState.playerStateMask`.
- `PlayerGearVisibility()`
- `PlayerGearVisibility(PlayerGearSlots Known, PlayerGearSlots Hidden, PlayerStateOrigin Source)`
- `CheckHidden(PlayerGearSlots slot) -> bool?` — Checks one named gear visibility slot: true if hidden, false if shown, null if unknown on this build.
- `DisplayName { get; } -> string` — Human-readable summary of hidden gear slots (never null).
- `Hidden { get; init; } -> PlayerGearSlots` — Which known slots are currently hidden (a set bit means hidden; clear means shown).
- `IsHidden(PlayerGearSlots slots) -> bool` — True when `slots` is non-empty, every requested slot is in `PlayerGearVisibility.Known`, and all of them are...
- `IsShown(PlayerGearSlots slots) -> bool` — True when `slots` is non-empty, every requested slot is in `PlayerGearVisibility.Known`, and none of them are...
- `Known { get; init; } -> PlayerGearSlots` — Which gear visibility slots were resolved and read on this build.
- `Shown { get; } -> PlayerGearSlots` — The known slots that are currently shown.
- `Source { get; init; } -> PlayerStateOrigin` — Where the read came from (server authority, client prediction, or replicated client world).

## PlayerGearVisibilityResult `0.2.58` — The answer to a per-slot gear visibility write (`PlayerStates.SetGearVisibility` and its overloads).
- `PlayerGearVisibilityResult(EntityId Entity, PlayerGearSlots Slots, PlayerGearSlots RequestedHidden, PlayerGearSlots? BeforeHidden, PlayerGearSlots? AfterHidden, PlayerGearVisibilityStatus Status, string? Reason, bool? Kept, bool? SaveTracked, bool? ReplicationTracked, bool? Persisted)`
- `AfterHidden { get; init; } -> PlayerGearSlots?` — The hidden slots right after the write; null when nothing was read.
- `BeforeHidden { get; init; } -> PlayerGearSlots?` — The hidden slots read right before the write; null when nothing was read.
- `Changed { get; } -> bool` — True when the write changed a slot, even if a later update overwrote it.
- `DisplayName { get; } -> string` — Human-readable summary of the write outcome (never null).
- `Entity { get; init; } -> EntityId` — The player entity the write targeted.
- `Kept { get; init; } -> bool?` — Whether all requested flags still matched at server readback after another game update.
- `Ok { get; } -> bool` — True when all requested slots were confirmed in the same session at readback.
- `Persisted { get; init; } -> bool?` — True when all requested slots were recorded in the current world's in-memory character data for the next save.
- `Reason { get; init; } -> string?` — Why it did not happen; null when `PlayerGearVisibilityResult.Ok`.
- `ReplicationTracked { get; init; } -> bool?` — Whether the engine's write-tracking bit marks `PlayerState` for replication on this build; null when unknown.
- `RequestedHidden { get; init; } -> PlayerGearSlots` — The requested hidden bitmask restricted to `Slots`.
- `SaveTracked { get; init; } -> bool?` — Whether the engine's write-tracking bit marks `PlayerState` for saves on this build; null when unknown.
- `Slots { get; init; } -> PlayerGearSlots` — The gear slots the call asked to update.
- `Status { get; init; } -> PlayerGearVisibilityStatus` — What became of the write.

## PlayerGearVisibilityStatus `0.2.58` — What became of a per-slot gear visibility write (`PlayerGearVisibilityResult.Status`).
enum: Written, Unchanged, StaleSession, NoComponent, OutOfRange, Refused, Faulted, Dropped

## PlayerGlideEvent — A player started or stopped gliding.
- `Duration { get; } -> TimeSpan` — How long the glide lasted (wall time); zero at the start.
- `Ended { get; } -> bool` — The glide ended (`PlayerGlideEvent.Started` is false).
- `Glider { get; } -> PlayerItem` — The glider in the player's equipment slot: the one that flies, with its stats.
- `Player { get; } -> Player` — The player who started or stopped gliding.
- `ShownGlider { get; } -> PlayerItem` `1.0.0` — The glider everybody sees: `PlayerGlideEvent.Glider`, unless a cosmetic glider or a mod's `Visuals.Set` shows...
- `Started { get; } -> bool` — True: the glide started.

## PlayerHotbarChangedEvent — The selected action bar slot or the item in hand changed: seen within 4 steps.
- `Before { get; } -> int` — The selected action bar slot before; -1 when unknown.
- `Held { get; } -> PlayerItem` — The item in hand now.
- `HeldBefore { get; } -> PlayerItem` — The item in hand before.
- `Now { get; } -> int` — The selected action bar slot now; -1 when unknown.
- `Player { get; } -> Player` — The player whose action bar or held item changed.

## PlayerInputButtons `0.2.58` — Typed action bits.
enum: None, Jump, Sprint, Sneak, SecondaryButton `0.2.80`

## PlayerInputFields `0.2.58` — Fields supported by the build or present on one server input sample.
enum: None, Move, Look, Jump, Sprint, Sneak, SecondaryButton `0.2.80`

## PlayerInputSample `0.2.58` — An immutable server input snapshot.
- `PlayerInputSample()`
- `PlayerInputSample(PlayerInputStatus Status, PlayerInputSource Source, PlayerInputFields Fields, ulong SampleStep, ulong ReadStep, Vector2 Move, Vector3 Look, PlayerInputButtons Held, PlayerInputButtons Pressed, PlayerInputButtons Released)`
- `AgeSteps { get; } -> ulong?` — Server steps elapsed since the sample was observed, or null if it has not been observed.
- `Fields { get; init; } -> PlayerInputFields` — Which values in the current sample are known.
- `Held { get; init; } -> PlayerInputButtons` — Current held actions.
- `Look { get; init; } -> Vector3` — The camera's unit forward vector in world space.
- `Move { get; init; } -> Vector2` — Local right (X) and forward (Y), clamped to unit length.
- `Pressed { get; init; } -> PlayerInputButtons` — Up-to-down edges for the current sample.
- `ReadStep { get; init; } -> ulong` — The server step of the read, or zero without a usable server input reader.
- `Released { get; init; } -> PlayerInputButtons` — Down-to-up edges for the current sample.
- `SampleStep { get; init; } -> ulong` — The step at which the server observed the last sample, or zero if it has seen none.
- `Source { get; init; } -> PlayerInputSource` — The origin of the most recent sample of this session, when known.
- `Status { get; init; } -> PlayerInputStatus` — Whether the input is fresh, stale, or unavailable.

## PlayerInputSession `0.2.58` — Identifies one player connection in one server world.
- `Entity { get; } -> EntityId` — The reusable entity ID.
- `Equals(PlayerInputSession other) -> bool`
- `static operator !=(PlayerInputSession left, PlayerInputSession right) -> bool`
- `static operator ==(PlayerInputSession left, PlayerInputSession right) -> bool`

## PlayerInputSource `0.2.58` — Where the server obtained the input.
enum: None, Replicated, Synthetic

## PlayerInputStatus `0.2.58` — Usability of the sample at the time of the read.
enum: Unavailable, Stale, Fresh

## PlayerItem — An item a player has or uses.
- `PlayerItem()` — Wraps a game item id.
- `PlayerItem(uint id)` — Wraps a game item id.
- `Category { get; } -> string` — The game's ItemCategory name: "Consumables", "Weapons", ...
- `DisplayName { get; } -> string` `0.2.32` — The name players see for the item in their hand or slot, as Kiln.Items' `InventorySlot.DisplayName` gives it (the...
- `DisplayNameSource { get; } -> DisplayNameSource` `0.2.32` — Where `PlayerItem.DisplayName` comes from (`DisplayNameSource.Derived` for no item).
- `Equals(PlayerItem other) -> bool` — True when both are the same item id.
- `Id { get; } -> uint` — The game's item id (FNV-1a of its GUID); 0 = none.
- `IsNone { get; } -> bool` — True when this is no item (`PlayerItem.Id` is 0).
- `Name { get; } -> string` — The game's name for it (what `GameItems` constants hold); "" when none or unreadable here.
- `static operator !=(PlayerItem a, PlayerItem b) -> bool` — True when the item ids differ.
- `static operator !=(PlayerItem a, string? name) -> bool` — The negation of the name comparison.
- `static operator !=(PlayerItem a, uint id) -> bool` — True when the item's id is not `id`.
- `static operator !=(string? name, PlayerItem a) -> bool` — The negation of the name comparison.
- `static operator !=(uint id, PlayerItem a) -> bool` — True when the item's id is not `id`.
- `static operator ==(PlayerItem a, PlayerItem b) -> bool` — True when both are the same item id.
- `static operator ==(PlayerItem a, string? name) -> bool` — True when the item's game name equals `name` (ordinal).
- `static operator ==(PlayerItem a, uint id) -> bool` — True when the item's id is `id`.
- `static operator ==(string? name, PlayerItem a) -> bool` — True when the item's game name equals `name` (ordinal).
- `static operator ==(uint id, PlayerItem a) -> bool` — True when the item's id is `id`.
- `SlotType { get; } -> string` — The game's EquipmentSlotType name: "Consumable", "MeleeWeapon", "Glider", ...

## PlayerJoinedEvent — A player logged in (their entity exists).
- `Player { get; } -> Player` — The player who logged in.
- `Sequence { get; } -> ulong` — kiln.players' running event number.
- `Step { get; } -> ulong` — The server-world step of the join.

## PlayerJumpEvent — A player jumped.
- `Count { get; } -> int` — Jumps since the last landing.
- `IsDoubleJump { get; } -> bool` — The jump was a double jump (`PlayerJumpEvent.Type` is one of the `JumpDouble*` states).
- `Player { get; } -> Player` — The player who jumped.
- `Type { get; } -> PlayerStateId` — `PlayerStateId.JumpDefault`, `PlayerStateId.JumpDoubleDefault`, ...

## PlayerKickedEvent `0.2.2` — Kiln kicked a player: `Players.Kick`, a ban, or a `PlayerLoginEvent` handler that refused.
- `Banned { get; } -> bool` — True when Kiln's ban list refused the connection.
- `By { get; } -> string?` — The mod that kicked; null for Kiln (a ban, a login refusal) or the console.
- `Name { get; } -> string` — The player's name, "" when unknown.
- `Player { get; } -> PlayerRef` — The player (Steam id 0 when the connection named only an account).
- `Reason { get; } -> string` — What the player was told.
