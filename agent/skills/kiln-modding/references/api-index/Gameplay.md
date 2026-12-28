# Gameplay (Kiln.Gameplay)

## AltarAction `0.2.30` — A Flame Altar action (the game's FlameAltarActionType).
enum: Abandon, Reclaim, RemoveWater, SetAsSpawn

## AltarActionEvent `0.2.30` — A player's Flame Altar action (the altar menu).
- `Action { get; } -> AltarAction` — What the player does.
- `Altar { get; } -> EntityId` — The Flame Altar (the game's base entity).
- `Player { get; } -> EntityId` — The player.
- `Position { get; } -> WorldPosition?` — Where the altar is; null when it has no position.

## BuildChangeBox `1.0.0` — The box round the building cells and terrain an action changed (`BuildEvent.ChangedBox`), in world metres.
- `BuildChangeBox()`
- `BuildChangeBox(WorldPosition Min, WorldPosition Max, bool Exact)`
- `Exact { get; init; } -> bool` — True when this is the smallest box that holds every cell that changed.
- `IsEmpty { get; } -> bool` — True when the action changed no cell: a prop (props are not cells), or a zone's refusal.
- `Max { get; init; } -> WorldPosition` — The high corner.
- `Min { get; init; } -> WorldPosition` — The low corner.

## BuildEvent — A building or terraforming operation of this step (Forge's BlockEvent.EntityPlaceEvent / BreakEvent).
- `ChangedBox { get; } -> BuildChangeBox?` `1.0.0` — The box of cells this action changed, so a mod that counts or watches blocks looks only there.
- `ChangedBoxReason { get; } -> string` `1.0.0` — Why `BuildEvent.ChangedBox` is null; empty when it is not.
- `DeniedByZone { get; } -> uint` — The id of the zone that refused it (0 = none).
- `IsPlacement { get; } -> bool` — True for placing a block or a prop.
- `IsRemoval { get; } -> bool` — True for dismantling a block, picking up a prop, or digging terrain (terraform type 0).
- `ItemId { get; } -> uint` — The shape's item (a block) or the prop's (a prop) for a placement, the material item for a dismantle; 0 for...
- `Kind { get; } -> BuildKind` — What the operation was.
- `Outcome { get; } -> BuildOutcome` — How it ended.
- `Player { get; } -> EntityId` — The player who did it.
- `Position { get; } -> WorldPosition` — Where the operation happened.
- `Target { get; } -> EntityId` — The prop entity (`BuildKind.PickUpProp`).
- `TerraformType { get; } -> int` — Terraform: 0 remove (dig), 1 add, 2-3 flatten, 4-5 overgrowth, 6-7 decay.
- `ZoneName { get; } -> string` — The name of that zone (empty when none or unknown).

## BuildKind — What a `BuildEvent` is about.
enum: PlaceBlock, PlaceProp, Dismantle, PickUpProp, Terraform

## BuildOutcome — How a building operation ended.
enum: Done, RefusedByGame, DeniedByZone, DeniedByObject `0.2.30`

## ContainerActionEvent `0.2.30` — A player sorts a container, switches its area deposit, or upgrades it to a bigger storage.
- `Action { get; } -> ContainerActionKind` — What the player does.
- `Container { get; } -> EntityId` — The container.
- `Enable { get; } -> bool` — AreaDeposit: the new state.
- `Player { get; } -> EntityId` — The player.

## ContainerActionKind `0.2.30` — What a `ContainerActionEvent` does.
enum: Sort, AreaDeposit, Upgrade

## ContainerTransferEvent `0.2.30` — A player moves items between two inventories: a container's and theirs, or two containers (the game's transfer action; a discard is `ItemTossEvent`).
- `Count { get; } -> int` — The amount the action asks for (the stack's count for One/Half/All as the server sees it).
- `From { get; } -> EntityId` — The entity owning the source inventory (the player, a chest, a station...).
- `FromSlot { get; } -> int` — The source slot, 0-based over `ContainerTransferEvent.From`'s inventories (8 per inventory page, in the order of its...
- `How { get; } -> ContainerTransferHow` — How the items move.
- `ItemId { get; } -> uint` — The item in the source slot (the game's `ItemId`); 0 if it could not be read.
- `Kind { get; } -> InteractionKinds` — The container side's kind (From when it is not the player, else To).
- `Player { get; } -> EntityId` — The player who moves the items.
- `To { get; } -> EntityId` — The entity owning the destination inventory.
- `ToSlot { get; } -> int` — The destination slot, as `ContainerTransferEvent.FromSlot`; -1 when the game picks the slot.

## ContainerTransferHow `0.2.30` — How a `ContainerTransferEvent` moves items (the game's InventoryActionType).
enum: One, Half, All, Amount

## CraftEvent — A craft request the game handles in this step (a player's craft at a station or by hand, or a mod's request).
- `Amount { get; } -> int` — How many times the recipe is crafted.
- `ByPlayer { get; } -> bool` — True when the operator is a player.
- `Operator { get; } -> EntityId` — Whose inventory pays and receives: a player, a chest, a villager.
- `RecipeId { get; } -> uint` — The recipe being crafted.
- `Station { get; } -> EntityId` — The entity with `Crafting`: a workbench, a villager, or the player itself (hand crafting).
- `StationPosition { get; } -> WorldPosition?` — Where the station is; null when it has no position.

## CraftResult — The game's result codes of one craft (the craft core).
enum: Other, Crafted, NoRoomForOutput, MissingMaterials, MissingCraftingProps

## DiscardKind — How a player discarded a stack (`ItemTossEvent.How`).
enum: Destroy, Trash

## EntityCategories — Kinds of entities for `EntityJoinLevelEvent` / `EntityLeaveLevelEvent` (from the template name, like `TemplateKind`).
enum: None, Player, Creature, Npc, Prop, Pickup, Other, All, Default

## EntityJoinLevelEvent — An entity was created in the server world (Forge: EntityJoinLevelEvent), by any path: spawners, NPC logic, loot, child entities, a player joining, the save loading...
- `ByKiln { get; } -> bool`
- `Category { get; } -> EntityCategories`
- `Entity { get; } -> EntityId`
- `IsPlayer { get; } -> bool` — True when the entity is a player.
- `Parent { get; } -> EntityId`
- `Position { get; } -> WorldPosition?`
- `Template { get; } -> Guid?`
- `TemplateInfo { get; } -> TemplateInfo?`
- `TemplateName { get; } -> string`

## EntityLeaveLevelEvent — An entity was destroyed (Forge: EntityLeaveLevelEvent): LifeTime ran out, the game culled or despawned it, its loot was taken, a queued destroy, `Spawn.Destroy`.
- `ByKiln { get; } -> bool`
- `Category { get; } -> EntityCategories`
- `Entity { get; } -> EntityId`
- `IsPlayer { get; } -> bool` — True when the entity was a player.
- `Parent { get; } -> EntityId`
- `Position { get; } -> WorldPosition?`
- `Template { get; } -> Guid?`
- `TemplateInfo { get; } -> TemplateInfo?`
- `TemplateName { get; } -> string`

## FlightLead `1.0.0` — How far a flying mount may lean ahead of the server on its own rider's screen.
- `FlightLead()` — A lead with the defaults named at each property.
- `Answer { get; init; } -> TimeSpan` — How long the mod's flight takes to lean once the server has the input (0 or more; tested up to 5 seconds).
- `Bank { get; init; } -> float` — The most it banks ahead, in degrees (0 or more; tested up to 90).
- `static Drawn { get; } -> FlightLeadReading` — In a player's own game: what the lead adds to their mount on their screen now.
- `Ease { get; init; } -> TimeSpan` — How long it takes to come and go when it is set, changed or held back (0 or more; tested up to 10 seconds).
- `Equals(FlightLead other) -> bool`
- `IsOff { get; } -> bool` — True when nothing is led: `FlightLead.Bank`, `FlightLead.Nose` and `FlightLead.Turn` are 0.
- `MostBank { get; init; } -> float` — The flight's greatest bank, in degrees (0 or more; tested up to 180): what a held left or right ends in.
- `MostClimb { get; init; } -> float` — The flight's steepest climb, in degrees of the nose (0 or more; tested up to 90).
- `MostDive { get; init; } -> float` — The flight's steepest dive, in degrees of the nose (0 or more; tested up to 90).
- `Nose { get; init; } -> float` — The most the nose goes ahead, up or down, in degrees (0 or more; tested up to 90).
- `static Off { get; } -> FlightLead` — No lead: the mount is drawn as the server sends it.
- `static operator !=(FlightLead left, FlightLead right) -> bool`
- `static operator ==(FlightLead left, FlightLead right) -> bool`
- `Pivot { get; init; } -> Vector3` — The point of the body the lean turns about: metres from its feet, X to its right, Y up, Z ahead (tested within...
- `Turn { get; init; } -> float` — The most it turns to the side ahead, in degrees (0 or more; tested up to 90).
- `ViewForFullBank { get; init; } -> float` — How far beside its heading the rider has to look for all of `FlightLead.MostBank`, in degrees (above 0; tested 0.1...

## FlightLeadReading `1.0.0` — What a `FlightLead` adds on this screen.
- `Bank { get; init; } -> float` — Degrees of bank added in the last frame, over to the right.
- `Delay { get; init; } -> TimeSpan` — How long Kiln reckons an answer of the server takes to this screen: the ping, the server's step and the game's own...
- `Equals(FlightLeadReading other) -> bool`
- `Mount { get; init; } -> EntityId` — The mount, or none.
- `Nose { get; init; } -> float` — Degrees added to the nose, up.
- `static operator !=(FlightLeadReading left, FlightLeadReading right) -> bool`
- `static operator ==(FlightLeadReading left, FlightLeadReading right) -> bool`
- `State { get; init; } -> FlightLeadState` — Whether it shows, and if not, why.
- `Turn { get; init; } -> float` — Degrees added to the heading, to the right.

## FlightLeadState `1.0.0` — Whether a `FlightLead` shows on this screen, and if not, why.
enum: None, Leading, Waiting, NoInput, Unavailable

## Gameplay — kiln.gameplay: player/world interaction events and protection zones.
- `static Available { get; } -> bool` — True when the native service is loaded on this game build (capability `kiln.gameplay`).
- `static Enable() -> bool` — Makes sure the native service delivers events to the bus.
- `static EntityEventsAvailable { get; } -> bool` — True when this build can provide entity lifecycle events (capability `gameplay.entity_events`).
- `static IsDenied(EntityId player, WorldPosition position, GameplayActions action, out uint zoneId) -> bool` — Would `action` by `player` at `position` be denied by a zone?
- `static IsDeniedInSphere(EntityId actor, WorldPosition center, double radius, GameplayActions action, out uint zoneId) -> bool` `0.2.56` — Would `action` by `actor` be denied anywhere in the sphere of `radius` metres around `center`?
- `static KindOf(EntityId entity) -> InteractionKinds` `0.2.30` — What an entity is for interactions (one flag; None for a player or an entity with no offers).
- `static Protect(ProtectionZone zone) -> ZoneHandle` — Adds a protection zone, owned by the calling mod (removed when it unloads).
- `static ProtectedObjects { get; } -> IReadOnlyList<ObjectProtectionHandle>` `0.2.30` — The protections of every mod now.
- `static ProtectObject(ProtectedObject value) -> ObjectProtectionHandle` `0.2.30` — Protects one object (per mod; ends at unload or Dispose).
- `static Recipe(uint id) -> GameplayRecipe?` — A recipe by id, or null.
- `static ReplaceNaturalSpawns(Guid from, Guid to, double chance = 1) -> IDisposable` — Natural spawns of `from` spawn `to` instead, with probability `chance` (0..1): decided inside the random spawner's...
- `static Status { get; } -> GameplayStatus?` — The service's state, or null when the native service is not loaded.
- `static readonly Unowned -> EntityId` `0.2.56` — The actor of something no player did: an explosion without an owner, a creature's terrain damage, a barrel, a meteor.
- `static WatchEntities(EntityCategories categories) -> IDisposable` — Which entities `EntityJoinLevelEvent` / `EntityLeaveLevelEvent` report: the union of every mod's requests...
- `static WatchTeleports(EntityId entity, bool watch = true) -> void` — Adds (or removes) a non-player entity to the teleport watch list, so `TeleportEvent` and `TeleportedEvent` fire for it.
- `static WorkshopRecipes(uint workshop) -> IReadOnlyList<uint>` — The recipe ids a workshop (a station kind; 0 = hand crafting) offers.
- `static Zones { get; } -> IReadOnlyList<ZoneHandle>` — Zones registered through this assembly.

## Gameplay.Inject — Sends the game's own request events from Kiln's ECS program (next step), as a client or villager would: the game validates them as usual, and they pass through the...
- `static Craft(EntityId operatorEntity, EntityId station, uint recipeId, int amount = 1) -> void` — A CraftRecipeEvent: `operatorEntity` pays and receives (a player, or a chest with an inventory), `station` has...
- `static Interact(EntityId guest, EntityId host, uint offerId) -> void` — An AcceptOfferedInteractionEvent (`offerId` = the host's current offer).
- `static Loot(EntityId guest, EntityId host, uint offerId = 0, bool lootAll = true, bool bypassInteraction = true) -> void` — A LootInteractionEvent.

## GameplayActions — Actions a protection zone can deny (and the action an event is about).
enum: None, Build, Break, Terraform, Interact, Loot, Craft, Spawn, Transfer `0.2.30`, Altar `0.2.30`, Station `0.2.45`, All

## GameplayCancelableEvent — Base of the cancelable gameplay events: a protected object (`GameplayCancelableEvent.DeniedByObject`) or a protection zone (`GameplayCancelableEvent.DeniedByZone`)...
- `DeniedByObject { get; } -> uint` `0.2.30` — Id of the protected object that denied this (`ObjectProtectionHandle.Id`; 0 = none).
- `DeniedByZone { get; } -> uint` — Id of the zone that denied this (0 = none).
- `Injected { get; } -> bool` — Sent by Kiln (`Inject`), not by the game.
- `ObjectName { get; } -> string` `0.2.30` — Name of that protection (`ProtectedObject.Name`; "" when none or unknown).
- `Step { get; } -> ulong` — Server-world step.
- `ZoneName { get; } -> string` — Name of that zone ("" when none or unknown).

## GameplayEvent — Base of the gameplay notifications.
- `Step { get; } -> ulong` — The server-world step the event was posted in.

## GameplayItemStack — A stack of items (item id as the game's `ItemId`, see Kiln.Items).
- `GameplayItemStack()`
- `GameplayItemStack(uint ItemId, int Count)`
- `Count { get; init; } -> int` — How many.
- `ItemId { get; init; } -> uint` — The item's id (the game's `ItemId`); 0 in a recipe's inputs means an input category.

## GameplayRecipe — A recipe of the game's recipe registry.
- `GameplayRecipe(uint Id, uint Workshop, IReadOnlyList<GameplayItemStack> Inputs, IReadOnlyList<GameplayItemStack> Outputs, TimeSpan Duration, ulong RequiredProps)`
- `Duration { get; init; } -> TimeSpan` — How long a craft takes.
- `HasCategoryInputs { get; } -> bool` — True when an input is a category (item 0: "any wood") rather than one item.
- `Id { get; init; } -> uint` — The recipe's id.
- `Inputs { get; init; } -> IReadOnlyList<GameplayItemStack>` — What a craft takes.
- `Outputs { get; init; } -> IReadOnlyList<GameplayItemStack>` — What a craft makes.
- `RequiredProps { get; init; } -> ulong` — A bit mask of the crafting props that must be near the station (a bit per prop in the game's table of crafting props).
- `Workshop { get; init; } -> uint` — The id of the workshop (station) that crafts it.

## GameplayStatus — Native status of kiln.gameplay.
- `GameplayStatus(bool Intercept, bool Inject, bool CraftHook, bool BuildHooks, bool TerraformHook, bool SpawnHook, bool Teleports, bool WorldRunning, int Zones, int Subscribers, ulong Steps, ulong EventsSeen, ulong Dispatched, ulong Canceled, ulong Denied, ulong HookRecords)`
- `BuildHooks { get; init; } -> bool` — True when the building core is hooked.
- `Canceled { get; init; } -> ulong` — How many Pre events were neutralized.
- `CraftHook { get; init; } -> bool` — True when the craft core is hooked.
- `Denied { get; init; } -> ulong` — How many hook operations zones refused.
- `Discard { get; init; } -> bool` — Discard actions (`ItemTossEvent`) are read on this build.
- `DiscardsCanceled { get; init; } -> ulong` — Discard actions canceled so far.
- `DiscardsSeen { get; init; } -> ulong` — Discard actions read so far.
- `Dispatched { get; init; } -> ulong` — How many events were handed to subscribers.
- `EntitiesFiltered { get; init; } -> ulong` — Creations/destructions the hooks saw outside the categories.
- `EntitiesJoined { get; init; } -> ulong` — Entity creations reported so far.
- `EntitiesLeft { get; init; } -> ulong` — Entity destructions reported so far.
- `EntityCategories { get; init; } -> EntityCategories` — Categories reported now.
- `EntityHooks { get; init; } -> bool` — createEntity / destroyEntity are hooked (entity lifecycle events work).
- `EventsSeen { get; init; } -> ulong` — How many pending records were read (all types).
- `HookRecords { get; init; } -> ulong` — How many hook records were reported in Post.
- `Inject { get; init; } -> bool` — True when `Inject` works: Kiln's program is registered and the game's emitter was found.
- `Intercept { get; init; } -> bool` — True when pending events are read in Pre.
- `SpawnHook { get; init; } -> bool` — True when the random spawners' spawn is hooked.
- `Steps { get; init; } -> ulong` — How many Pre passes read pending events.
- `Subscribers { get; init; } -> int` — How many event subscriptions there are.
- `Teleports { get; init; } -> bool` — True when Teleport components are watched.
- `TerraformHook { get; init; } -> bool` — True when the terraforming impact is hooked.
- `WorldRunning { get; init; } -> bool` — True when a server world is stepping.
- `Zones { get; init; } -> int` — How many protection zones are registered.

## GrappleAnchor `0.2.80` — An owned pull-self point.
- `Active { get; } -> bool` — True while this point is registered.
- `DisplayName { get; } -> string` — A short name for logs.
- `Dispose() -> void` — Ends this mod's point and releases everyone on it.
- `Entity { get; } -> EntityRef` — The attached body, or none for a free point.
- `Live { get; } -> bool` — Whether the point was read where it is now.
- `Move(WorldPosition position) -> bool` — Moves a free point.
- `Options { get; } -> GrappleAnchorOptions` — The settings this point was made with.
- `Players { get; } -> IReadOnlyList<EntityId>` — Players currently on the line.
- `Position { get; } -> WorldPosition` — Current world point in metres.
- `Range { get; } -> double` — The starting range in metres.
- `TimeLeft { get; } -> TimeSpan?` — Time left on the server's game clock.
- `Velocity { get; } -> Vector3` — How fast the point goes, in metres a second.

## GrappleAnchorOptions `0.2.80` — Settings for a collisionless pull-self point.
- `ArrivalDistance { get; init; } -> double` — How close the player's feet must come, in metres.
- `From { get; init; } -> OfferOrigin` — On an entity, a named joint or, by default, the entity root.
- `GameRope { get; init; } -> bool` — On an entity, whether the game draws its own rope to that body, on every screen and also for players without Kiln.
- `Lifetime { get; init; } -> TimeSpan?` — Time in the server's game clock.
- `Offset { get; init; } -> Vector3` — On an entity, metres from the root, joint or slot.
- `Players { get; init; } -> IReadOnlyList<EntityId>?` — Only these current player sessions.
- `Range { get; init; } -> double` — Maximum distance in metres to start a shot.
- `Slot { get; init; } -> RideSlot?` — On an entity, one slot of its body as it is animated on the server now, never at rest.

## GrappleAnchors `0.2.80` — Points the game's own hook can pull a player to.
- `static Add(WorldPosition position, Action<GrappleChange> changed, GrappleAnchorOptions? options = null) -> GrappleAnchor` — Adds a free point.
- `static Attach(EntityRef entity, Action<GrappleChange> changed, GrappleAnchorOptions? options = null) -> GrappleAnchor` — Follows a captured entity, a joint or a slot.
- `static CanUse(EntityId player) -> bool` — Whether this session's game supports moving points.
- `static Own() -> IReadOnlyList<GrappleAnchor>` — A snapshot of your mod's active points, oldest first.

## GrappleCandidate `0.2.61` — One pull-target candidate, as the game's eligibility check sees it.
- `GrappleCandidate(EntityId Player, EntityId Target, bool Original, bool HasPullAnchor, bool? FlyingEnemy, string DisplayName)`
- `DisplayName { get; init; } -> string` — A never-empty label (a derived one when null or empty was given).
- `Facts { get; } -> GrappleFacts` — The facts known for this candidate.
- `FlyingEnemy { get; init; } -> bool?` — True when the selector found both enemy and flying behavior on the actor.
- `HasPullAnchor { get; init; } -> bool` — The actor has a pull anchor (always true here: the game only finds anchors).
- `Original { get; init; } -> bool` — The game's own answer (its skill rule).
- `Player { get; init; } -> EntityId` — The player the game picks a hook target for.
- `Target { get; init; } -> EntityId` — The candidate's actor (the root of the anchor the game found).

## GrappleChange `0.2.80` — A change for one player at one point, on the server tick thread.
- `AimedAt { get; } -> WorldPosition` — Where the point was when this step began, which is where the game pulled the player to.
- `Anchor { get; } -> GrappleAnchor` — The point that owns this pull.
- `DisplayName { get; } -> string` — A short name for logs.
- `Kind { get; } -> GrappleChangeKind` — What happened, including the reason for an early end.
- `Player { get; } -> EntityId` — The player in the session that took hold.
- `Position { get; } -> WorldPosition` — The player's feet on this step, or their last known position on loss.
- `Target { get; } -> WorldPosition` — Where the point is now, after this step's movement.

## GrappleChangeKind `0.2.80` — One hook taking hold, arriving or ending without arrival.
enum: Held, Arrived, Cancelled, Died, Travel, Disconnected, TargetGone, Expired, Removed

## GrappleDecision `0.2.61` — A mod's answer about one Grounding Hook pull-target candidate (`GrappleTargets.Subscribe`).
enum: Original, Accept, Reject

## GrappleFacts `0.2.61` — The facts a subscriber needs about a candidate.
enum: None, FlyingEnemy

## GrappleLine `0.2.80` — A player on the line to a moving point, as this screen sees it.
- `Body { get; init; } -> EntityId` — The body the point is on, or none for a free point.
- `DisplayName { get; } -> string` — A short name for logs.
- `Drawn { get; init; } -> bool` — True: `GrappleLine.Point` goes with the body as this screen draws it, in every frame.
- `Equals(GrappleLine other) -> bool`
- `GameRope { get; init; } -> bool` — Whether the game was asked to draw its own rope to the body (`GrappleAnchorOptions.GameRope`).
- `static operator !=(GrappleLine left, GrappleLine right) -> bool`
- `static operator ==(GrappleLine left, GrappleLine right) -> bool`
- `Player { get; init; } -> EntityId` — The player on the line.
- `Point { get; init; } -> WorldPosition` — Where the point is now, in metres.

## GrappleLines `0.2.80` — The players on a line to a moving point, on this player's screen: for a rope, a sound or a picture of your own.
- `static All { get; } -> IReadOnlyList<GrappleLine>` — Everyone on a line now.
- `static Of(EntityId player) -> GrappleLine?` — The line this player is on, or null.

## GrappleNames `0.2.61` — Display names of the grapple values.
- `static DisplayName(this GrappleDecision decision) -> string` — A never-empty name of `decision`.
- `static DisplayName(this GrappleFacts facts) -> string` — A never-empty name of `facts` ("No facts" for none; a list otherwise).

## GrappleReadiness `0.2.61` — Where one registration of `GrappleTargets.Subscribe` stands: which of its required facts this process supplies, which the authority (the server) declared for the same...
- `GrappleReadiness(GrappleFacts Local, GrappleFacts Authority, GrappleFacts Matched, string Reason, string DisplayName)`
- `Authority { get; init; } -> GrappleFacts` — The required facts the authority declared for the same id and revision (on the authority itself: `Local`).
- `DisplayName { get; init; } -> string` — A never-empty label.
- `Local { get; init; } -> GrappleFacts` — The required facts this process supplies (`GrappleFacts.None` when the eligibility row is off here).
- `Matched { get; init; } -> GrappleFacts` — The required facts both sides supply.
- `Ready { get; init; } -> bool` — The registration is live and matched here: its subscriber is asked (for the players whose clients match, on the...
- `Reason { get; init; } -> string` — Why it stands so (never empty).

## GrappleTargets `0.2.61` — A mod's say in the Grounding Hook's pull-target eligibility: which actors a player may pull to them.
- `static Available { get; } -> bool` — The native link resolves here and is not failed (`GrappleTargets.EligibilityCapability`).
- `static DisplayName { get; } -> string` — A never-empty name of this API.
- `const EligibilityCapability = "gameplay.grapple_eligibility" -> string` — Capability row: the native link resolves on this build and is not failed (kiln-gameplay).
- `const FlyingEnemyCapability = "gameplay.grapple_flying_enemy" -> string` — Capability row: `GrappleCandidate.FlyingEnemy` is supplied (the game's own fact for the check).
- `static Readiness(string id) -> GrappleReadiness` — Where this mod's registration `id` stands here (see `GrappleReadiness`): on the authority its own facts (and how...
- `static Subscribe(string id, string revision, GrappleFacts requires, Func<GrappleCandidate, GrappleDecision> decide) -> IDisposable` — Asks `decide` about every pull-target candidate whose `requires` facts are known, where the other side matches this...

## HammerMaterialResult `0.2.44` — What `HammerMaterials.Set` did.
- `HammerMaterialResult(bool Ok, string? Reason)`
- `Ok { get; init; } -> bool` — The player's hammer places in the material from now on.
- `Reason { get; init; } -> string?` — Why not; null when `Ok`.

## HammerMaterials `0.2.44` — A voxel material per player for the game's own hammer: while a player has one, every shape that player's hammer places is made of it instead of the material the...
- `static Available { get; } -> bool` — Hammer materials can be set here: the row is on and kiln.gameplay.hammer is there.
- `const Capability = "gameplay.hammer_material" -> string` — The capability row: available where kiln-gameplay found the hammer's material site on this game build (hooked at the...
- `static Clear(EntityId player) -> bool` — Takes away `player`'s hammer material if the calling mod set it: the selected item's material is used again.
- `static MaterialOf(EntityId player) -> int?` — The cell id of `player`'s hammer material (set by any mod), or null when none.
- `static Set(EntityId player, int cellId) -> HammerMaterialResult` — Sets `player`'s hammer material: every shape that player's hammer places from now on is made of the voxel material...

## IEntityLifecycleEvent — Fields shared by `EntityJoinLevelEvent` and `EntityLeaveLevelEvent`.
- `ByKiln { get; } -> bool` — Created / destroyed outside the game's sim step: by Kiln (Kiln.Spawn, a service, a mod's Pre/Post code), not by a...
- `Category { get; } -> EntityCategories` — The entity's category.
- `Entity { get; } -> EntityId` — The entity that joined or left the world.
- `Parent { get; } -> EntityId` — The entity this one belongs to (a creature for its weakspot), or None.
- `Position { get; } -> WorldPosition?` — Where it was (metres); null when it has no transform.
- `Template { get; } -> Guid?` — Template GUID (null for entities without one).
- `TemplateInfo { get; } -> TemplateInfo?` — Kiln.Spawn's template record (name, display name, kind), or null.
- `TemplateName { get; } -> string` — The engine's template name ("Enemy_Vukah_Melee"), or "".

## InteractEvent — Someone accepts an interaction offer: E on a chest, door, workstation, bed, portal, NPC (villagers send it too).
- `ByPlayer { get; } -> bool` — True when the guest is a player.
- `Guest { get; } -> EntityId` — Who accepts the offer: a player or a villager.
- `Host { get; } -> EntityId` — The entity whose offer is accepted: a chest, a door, a station, a bed, a portal, an NPC.
- `HostPosition { get; } -> WorldPosition?` — Where the host is; null when it has no position.
- `Kind { get; } -> InteractionKinds` `0.2.30` — What the host is (one flag).
- `OfferId { get; } -> uint` — The id of the offer that is accepted.

## InteractionKinds `0.2.30` — What an interaction's host is, by Kiln's own rules over the host's template, the same tests Kiln.Stations and Kiln.Bases use (stations; Flame Altars; containers: an...
enum: None, Container, Door, Station, Altar, Bed, Switch, Portal, Npc, Creature, Other, All

## InteractionResultEvent — The game's answer to an interaction attempt of the previous step (Pre phase): accepted, or declined (including the ones Kiln declined).
- `Accepted { get; } -> bool` — True when the game accepted the attempt; false when it was declined.
- `Guest { get; } -> EntityId` — Who tried to interact.
- `Host { get; } -> EntityId` — The entity they tried to interact with.
- `OfferId { get; } -> uint` — The id of the offer.

## ItemCraftedEvent — The game ran its craft core once (one unit of a craft request, or an automated station's cycle).
- `ByPlayer { get; } -> bool` — True when the operator is a player.
- `Operator { get; } -> EntityId` — Whose inventory paid and received.
- `Outputs { get; } -> IReadOnlyList<GameplayItemStack>` — The recipe's outputs for one craft (what arrived when `ItemCraftedEvent.Succeeded`).
- `RawResult { get; } -> int` — The game's raw result code; 0 is success.
- `RecipeId { get; } -> uint` — The recipe that was crafted.
- `Result { get; } -> CraftResult` — The game's result code, as a named value.
- `Station { get; } -> EntityId` — The entity that did the crafting: a workbench, a villager, or the player (hand crafting).
- `StationPosition { get; } -> WorldPosition?` — Where the station is; null when it has no position.
- `Succeeded { get; } -> bool` — True when the craft went through (`ItemCraftedEvent.RawResult` is 0).
- `WorkshopId { get; } -> uint` — The id of the workshop the recipe belongs to.

## ItemPickingUpEvent `0.2.4` — The game is about to give a receiver a drop with no interaction offer that it is standing on.
- `ItemPickingUpEvent(DecisionId id, EventEntityKey receiver, EventEntityKey ground, ItemId item, int amount, WorldPosition? position, ulong exposureEpoch)` — Makes the event (Kiln posts it; a mod has no reason to).
- `Amount { get; } -> int` — The drop's raw amount (read only: the game takes the whole drop away once it has given what it read, so another...
- `ExposureEpoch { get; } -> ulong` — Kiln's number of this sampled exposure (unique in the process): a new one after the receiver left and came back...
- `GroundEntity { get; } -> EntityId` — The item on the ground (its drop entity).
- `GroundKey { get; } -> EventEntityKey` — Which life of the item on the ground.
- `Id { get; } -> DecisionId` — The decision; the same id is on its `DecisionCompletedEvent`.
- `Involves(EntityId entity) -> bool` — Whether the event is about `entity` (the receiver or the item on the ground).
- `Item { get; } -> ItemId` — The item.
- `Position { get; } -> WorldPosition?` — Where the drop was when the step began; null when it had no position then.
- `Receiver { get; } -> EntityId` — The entity that would get the item (a player, or a character standing in for one).
- `ReceiverKey { get; } -> EventEntityKey` — Which life of the receiver.

## ItemPickupEvent — Items arrived in an inventory in the previous step (the game's PickupEvent: the "+N" popup).
- `Count { get; } -> int` — How many arrived.
- `HiddenInUi { get; } -> bool` — The game's flag for a pickup that shows no popup.
- `ItemId { get; } -> uint` — The item that arrived (the game's `ItemId`).
- `Position { get; } -> WorldPosition` — Where the pickup happened.
- `Receiver { get; } -> EntityId` — The inventory owner the items arrived with.
- `SlotIndex { get; } -> int` — The index of the slot they went to, in `ItemPickupEvent.SlotInventory`.
- `SlotInventory { get; } -> EntityId` — The 8-slot inventory entity the items went to, and the slot index.
- `Source { get; } -> EntityId` — Where the items came from (none for crafting output).

## ItemTossEvent — A player is about to discard an item stack from an inventory (Forge: ItemTossEvent).
- `Count { get; } -> int` — How many items the stack holds.
- `How { get; } -> DiscardKind` — How the player discards it.
- `Inventory { get; } -> EntityId` — The inventory entity of the slot (a player's bag, a chest's inventory link).
- `ItemEntity { get; } -> EntityId` — The stack's own entity (gear with level, perks, durability), or None.
- `ItemId { get; } -> uint` — The game's item id in that slot (Kiln.Items `ItemId`); 0 if the slot could not be read.
- `Player { get; } -> EntityId` — The player who discards the stack.
- `PlayerPosition { get; } -> WorldPosition?` — Where the player is; null when it has no position.
- `SlotIndex { get; } -> int` — The index of the slot in `ItemTossEvent.Inventory`.

## LootEvent — A loot interaction: take an item lying in the world, loot a container all at once, harvest a plant, gather produce (Forge's EntityItemPickupEvent).
- `BypassInteraction { get; } -> bool` — The game's `bypassInteraction` flag of the request.
- `ByPlayer { get; } -> bool` — True when the guest is a player.
- `GameCollected { get; } -> bool` `1.0.0` — True when the game itself collects a loose drop near the player (the player's auto-collect loose loot option, or the...
- `Guest { get; } -> EntityId` — Who receives: a player, or a chest / villager for mod-sent loot.
- `Host { get; } -> EntityId` — What is looted: the item pickup, container, plant, animal.
- `HostPosition { get; } -> WorldPosition?` — Where the looted entity is; null when it has no position.
- `Kind { get; } -> InteractionKinds` `0.2.30` — What the host is (one flag).
- `LootAll { get; } -> bool` — The game's `lootAll` flag of the request.
- `OfferId { get; } -> uint` — The id of the loot offer.

## NaturalSpawnEvent — A random spawner (the world's natural enemy and wildlife spawns, which run near players) created a creature this step (Forge's LivingSpawnEvent.CheckSpawn).
- `Entity { get; } -> EntityId` — The creature the spawner made; none for a spawn that a zone refused.
- `Position { get; } -> WorldPosition` — Where it spawned.
- `Replaced { get; } -> bool` — A `Gameplay.ReplaceNaturalSpawns` rule swapped the spawner's template: `NaturalSpawnEvent.Template` is the replacement.
- `Template { get; } -> Guid` — The GUID of the creature's template.

## ObjectProtectionHandle `0.2.30` — A registered object protection.
- `Active { get; } -> bool` — False once the entity is gone (destroyed, or the world ended); the handle stays until disposed.
- `Dispose() -> void` — Removes the protection.
- `Id { get; } -> uint` — The protection's id, as `GameplayCancelableEvent.DeniedByObject` reports it.
- `Object { get; } -> ProtectedObject` — The protection as it is registered now (`ObjectProtectionHandle.Update` replaces it).
- `Update(ProtectedObject value) -> void` — Replaces the protection (the same entity rules as `Gameplay.ProtectObject`); an inactive protection becomes active...

## OfferAccepted — Someone accepted an offer of yours.
- `OfferAccepted()`
- `OfferAccepted(EntityId Player, EntityId Entity)`
- `Entity { get; init; } -> EntityId` — The entity the offer is on.
- `Player { get; init; } -> EntityId` — The player who accepted the offer.

## OfferOptions — Optional settings of an offer.
- `BuildMode { get; init; } -> bool` — Usable in build mode too (allowedAsBuildingSpark).
- `From { get; init; } -> OfferOrigin` `0.2.80` — Where to measure `OfferOptions.Reach`.
- `LowPriority { get; init; } -> bool` — Other offers nearby win the prompt (the game's reduceInteractionWeight).
- `RangeMeters { get; init; } -> byte` — How close the player must be to the entity's position, in metres (1..255); 0 = 32.
- `Reach { get; init; } -> double?` `0.2.80` — Metres from `OfferOptions.From` to the player's feet.
- `Sequence { get; init; } -> uint` — The interaction sequence (`OfferSequences`); 0 = Touch.

## OfferOrigin `0.2.80` — Where a creature's own prompt reach starts.
- `Equals(OfferOrigin other) -> bool`
- `static Joint(string name) -> OfferOrigin` — A named joint of the creature's skeleton.
- `JointName { get; } -> string?` — The requested joint, or null for the skin.
- `static operator !=(OfferOrigin left, OfferOrigin right) -> bool`
- `static operator ==(OfferOrigin left, OfferOrigin right) -> bool`
- `static Skin { get; } -> OfferOrigin` — The creature's oriented body envelope.

## Offers — Interaction offers on any entity: the prompt a player accepts with E, and your handler when they do.
- `static Add(EntityId entity, string? text, uint verb, Action<OfferAccepted> handler, OfferOptions? options = null) -> void` — Puts an offer on `entity`: players near it see a prompt; `handler` runs (tick thread, as your mod) each time one...
- `static Available { get; } -> bool` — True when the server can change offer components, intercept interactions, and read positions.
- `static CustomVerbId(string text) -> uint` — The prompt-word id `Offers.Add` uses for a custom text (EMF's: FNV-1a-32 of "emf.verb:" + text, UTF-8).
- `static Get(EntityId entity) -> OfferOptions?` `0.2.80` — Effective options of the caller's active or pending offer, including a queued replacement.
- `static IsActive(EntityId entity) -> bool` — The calling mod has an offer on `entity` (pending or active; EMF's offer_active).
- `static List() -> IReadOnlyList<(EntityId Entity, string Owner, uint Verb, long Accepts)>` — The offers of every mod: entity, owner mod id ("kiln" for none), verb id, accepts (for admin tools).
- `static PickOf(EntityId player) -> EntityId` `0.2.80` — The interaction root the server picked for this player's next press, or None if empty or unreadable.
- `static Remove(EntityId entity) -> bool` — Takes your offer off `entity`: Kiln removes only the components it added (within a step or two).
- `static Replace(EntityId entity, string? text, uint verb, Action<OfferAccepted> handler, OfferOptions? options = null) -> void` `0.2.77` — Takes your offer off `entity` and puts this one on as soon as the game lets it, a step or two later, without your...
- `static SpawnWithOffer(string template, WorldPosition position, string? text, uint verb, Action<OfferAccepted> handler, OfferOptions? options = null, SpawnOptions? spawn = null) -> Task<EntityId>` — Spawns `template` (as `Spawn.Entity`) and puts an offer on it.
- `static Status(EntityId entity) -> OfferStatus` — Where the calling mod's offer on `entity` stands.
- `static TryAdd(EntityId entity, string? text, uint verb, Action<OfferAccepted> handler, out string reason, OfferOptions? options = null) -> bool` — `Offers.Add` that returns false and the reason instead of throwing.
- `static TryReplace(EntityId entity, string? text, uint verb, Action<OfferAccepted> handler, out string reason, OfferOptions? options = null) -> bool` `0.2.77` — `Offers.Replace` that returns false and the reason instead of throwing.

## OfferSequences — What the player plays when accepting (interaction sequences).
- `const ButtonPress = 2942390232 -> uint` — The button press sequence.
- `const Touch = 1045531071 -> uint` — A short touch, no screen (the default).

## OfferStatus — Where an offer stands.
enum: None, Pending, Active, Removing

## OfferVerbs — Prompt words (loca tag ids of the game) for `Offers.Add`.
- `const Activate = 2166119838 -> uint` — The loca tag id of the game's prompt word with this field's name (Use, Open, Talk, Read, Sit, Sleep, Pet, Touch...
- `const Collect = 2425743549 -> uint` — The loca tag id of the game's prompt word with this field's name (Use, Open, Talk, Read, Sit, Sleep, Pet, Touch...
- `const Enter = 2019553657 -> uint` — The loca tag id of the game's prompt word with this field's name (Use, Open, Talk, Read, Sit, Sleep, Pet, Touch...
- `const Inspect = 638032107 -> uint` — The loca tag id of the game's prompt word with this field's name (Use, Open, Talk, Read, Sit, Sleep, Pet, Touch...
- `const Open = 204358933 -> uint` — The loca tag id of the game's prompt word with this field's name (Use, Open, Talk, Read, Sit, Sleep, Pet, Touch...
- `const Pet = 1834705559 -> uint` — The loca tag id of the game's prompt word with this field's name (Use, Open, Talk, Read, Sit, Sleep, Pet, Touch...
- `const Press = 1865818160 -> uint` — The loca tag id of the game's prompt word with this field's name (Use, Open, Talk, Read, Sit, Sleep, Pet, Touch...
- `const Read = 1662597084 -> uint` — The loca tag id of the game's prompt word with this field's name (Use, Open, Talk, Read, Sit, Sleep, Pet, Touch...
- `const Release = 2928998250 -> uint` — The loca tag id of the game's prompt word with this field's name (Use, Open, Talk, Read, Sit, Sleep, Pet, Touch...
- `const Rest = 1660103147 -> uint` — The loca tag id of the game's prompt word with this field's name (Use, Open, Talk, Read, Sit, Sleep, Pet, Touch...
- `const Sit = 3753371512 -> uint` — The loca tag id of the game's prompt word with this field's name (Use, Open, Talk, Read, Sit, Sleep, Pet, Touch...
- `const Sleep = 3303076299 -> uint` — The loca tag id of the game's prompt word with this field's name (Use, Open, Talk, Read, Sit, Sleep, Pet, Touch...
- `const Take = 870679286 -> uint` — The loca tag id of the game's prompt word with this field's name (Use, Open, Talk, Read, Sit, Sleep, Pet, Touch...
- `const Talk = 3649444939 -> uint` — The loca tag id of the game's prompt word with this field's name (Use, Open, Talk, Read, Sit, Sleep, Pet, Touch...
- `const Touch = 413737516 -> uint` — The loca tag id of the game's prompt word with this field's name (Use, Open, Talk, Read, Sit, Sleep, Pet, Touch...
- `const Use = 641956883 -> uint` — The loca tag id of the game's prompt word with this field's name (Use, Open, Talk, Read, Sit, Sleep, Pet, Touch...

## PiecePlacingEvent `1.0.0` — A player is about to place a building piece (a block or blueprint piece, or a prop) with the build tool.
- `PiecePlacingEvent(DecisionId id, EventEntityKey player, BuildKind kind, ItemId item, ItemId material, WorldPosition position, Quaternion rotation)` — Makes the event (Kiln posts it; a mod has no reason to).
- `DisplayName { get; } -> string` — What players call the piece, never null or empty: the game's text for `PiecePlacingEvent.Item`, else a name made...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `PiecePlacingEvent.DisplayName` comes from.
- `Id { get; } -> DecisionId` — The decision; the same id is on its `DecisionCompletedEvent`.
- `Involves(EntityId entity) -> bool` — Whether the event is about `entity` (the player).
- `Item { get; } -> ItemId` — The piece's item (the block or blueprint piece, or the prop).
- `Kind { get; } -> BuildKind` — `BuildKind.PlaceBlock` (a block or blueprint piece) or `BuildKind.PlaceProp`.
- `Material { get; } -> ItemId` — The material item the block is built from; `ItemId.None` for a prop.
- `Player { get; } -> EntityId` — The player placing the piece.
- `PlayerKey { get; } -> EventEntityKey` — Which life of the player.
- `Position { get; } -> WorldPosition` — Where the player aims to place the piece (world metres).
- `Rotation { get; } -> Quaternion` — The piece's rotation as the player aims it.

## ProtectedObject `0.2.30` — One protected object: a chest, door, station, altar, bed, switch...
- `AllowAdmins { get; init; } -> bool` — Players with the game's admin bit are allowed too.
- `AllowedSteamIds { get; init; } -> IReadOnlyCollection<ulong>` — SteamID64s of the players allowed (the owners).
- `Deny { get; init; } -> GameplayActions` — Interact, Loot, Transfer, Break (dismantle or pick up this prop) and Altar are meaningful here.
- `Entity { get; init; } -> EntityId` — The entity (not a player).
- `Name { get; init; } -> string` — The protection's name, as `GameplayCancelableEvent.ObjectName` reports it.
- `Slots { get; init; } -> IReadOnlyCollection<int>?` — Transfer only: the slots that are protected (0-based in the container's inventory); null = all.

## ProtectionZone — A protected area: the listed actions are refused to every player who is not allowed.
- `AllowAdmins { get; init; } -> bool` — Players with the game's admin bit are allowed too.
- `AllowedSteamIds { get; init; } -> IReadOnlyCollection<ulong>` — SteamID64s of the players allowed in the zone (the owners).
- `Center { get; init; } -> WorldPosition` — The centre of a sphere or a cylinder.
- `Contains(WorldPosition p) -> bool` — True when `p` is inside the zone's shape.
- `Deny { get; init; } -> GameplayActions` — The actions refused to players who are not allowed in the zone (default: build, break, terraform, interact, loot).
- `Kinds { get; init; } -> InteractionKinds` `0.2.30` — Which hosts the zone's Interact, Loot and Transfer denies cover (default all).
- `Max { get; init; } -> WorldPosition` — The highest corner of a box (the highest height of a cylinder).
- `MaxY { get; init; } -> double` — The top of a cylinder (sets Max.Y); see `ProtectionZone.MinY`.
- `Min { get; init; } -> WorldPosition` — The lowest corner of a box (the lowest height of a cylinder).
- `MinY { get; init; } -> double` — Cylinder height range (sets Min.Y / Max.Y).
- `Name { get; init; } -> string` — The zone's name, as `GameplayCancelableEvent.ZoneName` reports it.
- `Overlap { get; init; } -> ZoneOverlap` `0.2.44` — How the zone combines with the zones it overlaps (default `ZoneOverlap.Combine`, as before).
- `Radius { get; init; } -> double` — The radius of a sphere or a cylinder, in metres (default 16).
- `Shape { get; init; } -> ZoneShape` — The zone's shape (default `ZoneShape.Sphere`).

## RideDrive `1.0.0` — Who steers a ridden creature.
enum: Seat, Mod

## RideExit `1.0.0` — How a ride ends.
enum: Normal, SafeFall, LetGo

## RideFlight `0.2.58` — Explicit flight configuration for a `RideSeat`: the mode and limits of every take-off the seat makes by itself.
- `RideFlight()`
- `RideFlight(RideFlightMode Mode, FlightProfile? Profile = null, FlightMomentum? Momentum = null)`
- `Deconstruct(out RideFlightMode Mode, out FlightProfile? Profile, out FlightMomentum? Momentum) -> void`
- `Equals(RideFlight other) -> bool`
- `Mode { get; init; } -> RideFlightMode` — Whether the seat uses hover or momentum flight.
- `Momentum { get; init; } -> FlightMomentum?` — Optional explicit coasting and turning limits for `RideFlightMode.Momentum`.
- `static operator !=(RideFlight left, RideFlight right) -> bool`
- `static operator ==(RideFlight left, RideFlight right) -> bool`
- `Profile { get; init; } -> FlightProfile?` — Optional explicit speed, climb, acceleration and ceiling limits.

## RideFlightMode `0.2.58` — The flight controller mode chosen when boarding a flying seat.
enum: Hover, Momentum

## RideMove `1.0.0` — The answer to `RideSeats.Move`.
- `RideMove()`
- `RideMove(RideMoveStatus Status, RideReason Reason, AttachmentOffset Offset)`
- `Offset { get; init; } -> AttachmentOffset` — The last confirmed place.
- `Reason { get; init; } -> RideReason` — Why it was refused, else `RideReason.None`.
- `Status { get; init; } -> RideMoveStatus` — Whether the move is accepted, on its way or done.

## RideMoveStatus `1.0.0` — Where a moved rider is.
enum: Refused, Moving, There

## RideReason `0.2.58` — Why a seat operation was refused or a ride ended.
enum: None, InvalidSeat, SeatBusy, RiderBusy, Stale, OutOfRange, Ineligible, Unavailable, AuthorityLost, ActionsUnavailable, ProtectionUnavailable, AttachmentRefused, TimedOut, Voluntary, Forced, Disconnected, OwnerUnloaded

## RideSeat `0.2.58` — A seat for one driver with an offset in the selected frame.
- `RideSeat()`
- `RideSeat(AttachmentEntity Body, AttachmentOffset Offset, float BoardingRange, bool InheritScale)`
- `BoardingRange { get; init; } -> float` — The maximum distance in metres from the rider to the body during boarding.
- `Body { get; init; } -> AttachmentEntity` — The captured server entity that carries the rider.
- `Drive { get; init; } -> RideDrive` `1.0.0` — Who steers from the first step on.
- `EaseIn { get; init; } -> AttachmentEase?` `0.2.80` — Draw the rider going from their last picture to the seat on each screen.
- `Flight { get; init; } -> RideFlight?` — Optional flight controller selection, defaulting to null for an ordinary ground seat.
- `GroundBlows { get; init; } -> bool` `0.2.77` — The rider strikes with their weapon as on the ground.
- `InheritScale { get; init; } -> bool` — Whether the rider inherits the body's scale.
- `Offset { get; init; } -> AttachmentOffset` — The rider's position in metres and orientation in the selected frame.
- `Slot { get; init; } -> RideSlot?` `0.2.74` — A slot of the body the rider goes with, from the first step on.
- `Target { get; init; } -> AttachmentTarget` — The seat frame, defaulting to the body root.

## RideSeats `0.2.58` — Boards, drives and exits a server-world seat while holding the winning creature lease.
- `static Board(RideSeat seat, EntityId player) -> RideSnapshot` — Reserves the seat and starts boarding.
- `static End(RideSessionId id) -> RideSnapshot` — Requests a voluntary exit.
- `static EndAs(RideSessionId ride, RideExit how) -> RideSnapshot` `1.0.0` — Ends the ride in a chosen way, on the ground or in the air.
- `static FlightLeadOf(RideSessionId ride) -> FlightLead?` `1.0.0` — The lead of a ride as it was set last, `FlightLead.Off` when none was, or null: no such ride of the calling mod's.
- `static Inspect(RideSessionId id) -> RideSnapshot` — Reads a seat session owned by the calling mod.
- `static Land(RideSessionId ride) -> LandingCheck` `1.0.0` — Lands right below and rides on.
- `static Land(RideSessionId ride, FlightLanding landing) -> LandingCheck` `1.0.0` — Lands at a chosen place, at a run, or right where the creature is (`LandingStyle.Drop`, without any check).
- `static Move(RideSessionId ride, AttachmentOffset to) -> RideMove` `1.0.0` — Moves the rider's place on the creature.
- `static Move(RideSessionId ride, AttachmentOffset to, TimeSpan over) -> RideMove` `1.0.0` — Moves the rider's place on the creature in `over`: straight from where they are, at an even pace.
- `static ReadFlight(RideSessionId ride) -> FlightReading` `1.0.0` — Reads the flight of a ride: phase, velocity, height, whether it can land here or take off here.
- `static SetDrive(RideSessionId ride, RideDrive drive) -> RideSnapshot` `1.0.0` — Chooses who steers: Kiln's seat, or only the mod.
- `static SetFlightLead(RideSessionId ride, FlightLead lead) -> RideSnapshot` `1.0.0` — How far the flying creature leans ahead of the server on its rider's own screen: they see their steering at once...
- `static SetSlot(RideSessionId ride, RideSlot? slot, TimeSpan over = default(TimeSpan)) -> RideSnapshot` `0.2.74` — Lets the rider go with a slot of the creature's body, or with its root again (null).
- `static SlotPlace(AttachmentEntity body, string slot) -> AttachmentOffset?` `0.2.74` — Where a slot of a creature's body is on its root now: metres, with the body's scale in them, and the joint's turn.
- `static TakeOff(RideSessionId ride) -> FlightState` `1.0.0` — Takes off with the ridden creature in Kiln's hover flight with the creature's own limits.
- `static TakeOff(RideSessionId ride, FlightTakeOff takeOff) -> FlightState` `1.0.0` — Takes off in a chosen way: from a stand or at a run, with a flight mode and limits.

## RideSessionId `0.2.58` — Identifies one ride of one body generation in a server world.
- `RideSessionId()`
- `RideSessionId(ulong World, EntityId Body, uint BodyGeneration, ulong Sequence)`
- `Body { get; init; } -> EntityId` — The reusable entity ID of the body carrying the rider.
- `BodyGeneration { get; init; } -> uint` — The body generation recorded in the attachment capture.
- `Sequence { get; init; } -> ulong` — The sequence assigned to this ride.
- `World { get; init; } -> ulong` — The server world session in which boarding began.

## RideSlot `0.2.74` — A slot of the mount's body that carries the rider along: its back when it leans, its body between the wings.
- `RideSlot()`
- `RideSlot(string Name)`
- `Name { get; init; } -> string` — The game's name of the slot, as in the body's `slots`: `Generic00`, `Chest`.
- `Rest { get; init; } -> AttachmentOffset?` — Where the slot is on the mount's root while the mount stands at rest (`RideSeats.SlotPlace` reads it).

## RideSnapshot `0.2.58` — The current state of a seat session.
- `RideSnapshot()`
- `RideSnapshot(RideSessionId Id, EntityId Rider, string Owner, RideStatus Status, RideReason Reason)`
- `Arrival { get; init; } -> AttachmentArrival` `0.2.80` — The rider's own last reported picture.
- `Drive { get; init; } -> RideDrive` `1.0.0` — Who steers.
- `EaseIn { get; init; } -> AttachmentEase?` `0.2.80` — The start requested on the seat.
- `FlightPhase { get; init; } -> FlightPhase` `1.0.0` — Ground, take-off, air, landing or falling.
- `GroundBlows { get; init; } -> bool` `0.2.77` — The seat has its rider strike as on the ground (`RideSeat.GroundBlows`).
- `Id { get; init; } -> RideSessionId` — The exact session identifier, or the default value for a request without a session.
- `Lease { get; init; } -> ControlLeaseId` `1.0.0` — The control lease of the ride, for `CreatureControl`.
- `MoveLeft { get; init; } -> TimeSpan` `1.0.0` — What is left of a move with a duration, on the server's clock.
- `MovingTo { get; init; } -> AttachmentOffset?` `1.0.0` — The newest place asked for with `RideSeats.Move`, until the rider is confirmed there; else null.
- `Offset { get; init; } -> AttachmentOffset` `1.0.0` — The rider's confirmed place on the creature, with a `RideSnapshot.Slot` the one on a creature at rest.
- `Owner { get; init; } -> string` — The ID of the mod that owns or requested the session, when known.
- `Placed { get; init; } -> AttachmentOffset` `0.2.74` — Where the server has the rider on the creature's root now, what a `RideSnapshot.Slot` did to them included.
- `Reason { get; init; } -> RideReason` — The reason for a refusal or exit, or `RideReason.None`.
- `Rider { get; init; } -> EntityId` — The player's entity ID, when known.
- `Slot { get; init; } -> RideSlot?` `0.2.74` — The slot of the body the rider goes with, or null: with its root.
- `Status { get; init; } -> RideStatus` — The current session phase or request outcome.

## RideStatus `0.2.58` — The phase of one seat session.
enum: Refused, Boarding, Active, Exiting, Ended

## TeleportedEvent — A watched entity was teleported this step (its TeleportCount changed).
- `Count { get; } -> int` — The entity's teleport count after this teleport.
- `Entity { get; } -> EntityId` — The entity that was teleported.
- `From { get; } -> WorldPosition` — Where it was before.
- `To { get; } -> WorldPosition` — Where it is now.

## TeleportEvent — A watched entity (every player; others with `Gameplay.WatchTeleports`) is about to be teleported by the game: fast travel, respawn, portal, admin teleport, kiln.world.
- `Entity { get; } -> EntityId` — The entity that is about to be teleported.
- `From { get; } -> WorldPosition` — Where it is now.
- `IsPlayer { get; } -> bool` — True when the entity is a player.
- `SearchesGround { get; } -> bool` — The game searches walkable ground near the destination.
- `Target { get; set; } -> WorldPosition` — The destination.
- `TargetEntity { get; } -> EntityId` — The spawn point / flame altar it travels to (none for a plain position).

## ZoneHandle — A registered zone.
- `Active { get; } -> bool` — True until the zone is removed.
- `Dispose() -> void` — Removes the zone.
- `Id { get; } -> uint` — The zone's id, as `GameplayCancelableEvent.DeniedByZone` reports it.
- `Update(ProtectionZone zone) -> void` — Replaces the zone's shape, actions and owners.
- `Zone { get; } -> ProtectionZone` — The zone as it is registered now (`ZoneHandle.Update` replaces it).

## ZoneOverlap `0.2.44` — How a `ProtectionZone` combines with the zones it overlaps.
enum: Combine, SmallestWins

## ZoneShape — Shape of a `ProtectionZone`.
enum: Sphere, Cylinder, Box
