# Spawn (Kiln.Spawn)

## CleanupResult — What `Spawn.CleanupTracked` did.
- `CleanupResult()`
- `CleanupResult(int Destroyed, int Missing, int Kept)`
- `Destroyed { get; init; } -> int` — Records whose entity was destroyed.
- `Kept { get; init; } -> int` — Records that did not match the tag / origin filter and stay tracked.
- `Missing { get; init; } -> int` — Records whose entity was not in the world; they are dropped.

## EntityDestroyedEvent — Kiln.Spawn destroyed an entity: `Spawn.Destroy` (`EntityDestroyedEvent.Reason` "destroy") or `Spawn.CleanupTracked` ("cleanup").
- `Entity { get; } -> EntityId` — The entity that was destroyed (its id no longer names anything).
- `Origin { get; } -> string` — Id of the mod that destroyed it.
- `Position { get; } -> WorldPosition?` — Where it was just before (null when unknown).
- `Reason { get; } -> string` — What destroyed it: `"destroy"` (`Spawn.Destroy`) or `"cleanup"` (`Spawn.CleanupTracked`).
- `Template { get; } -> Guid?` — Its template GUID; null when it could not be found out.
- `TemplateName { get; } -> string?` — Its template's engine name; null when it could not be found out.

## EntityInfo — An entity's template and transform at the moment of the call.
- `EntityInfo(EntityId Entity, Guid? Template, string? TemplateName, WorldPosition Position, float YawDegrees, bool IsTracked, ulong Serial, long? SpawnTime, EntityId Parent)`
- `DisplayName { get; } -> string` `0.2.32` — The name players see for the entity, never null or empty: the name of the item that placed it when the template's...
- `DisplayNameSource { get; } -> DisplayNameSource` `0.2.32` — Where `EntityInfo.DisplayName` comes from.
- `Entity { get; init; } -> EntityId` — The entity that was inspected.
- `IsTracked { get; init; } -> bool` — True when it is a live record in Kiln's per-world list of spawned entities.
- `ItemId { get; init; } -> uint` `upcoming` — The item its UsedItem component names - for a building prop the item that placed it (dismantling gives that item...
- `Parent { get; init; } -> EntityId` — Its parent in the engine's entity record; `EntityId.None` when it has none.
- `Position { get; init; } -> WorldPosition` — Where it is now.
- `Serial { get; init; } -> ulong` — Its tracker record's serial (`TrackedEntity.Serial`) when `IsTracked`, else 0.
- `SpawnTime { get; init; } -> long?` — The game's SpawnTime component of the entity (ECS time in nanoseconds); null when it has none.
- `Template { get; init; } -> Guid?` — The template GUID it was made from; null when unknown.
- `TemplateName { get; init; } -> string?` — The template's engine name; null when `Template` is null or not in the template list.
- `YawDegrees { get; init; } -> float` — Its rotation about +Y (up), in degrees.

## EntitySpawnedByOwnerEvent `0.2.51` — An entity spawned by a game actor sequence, projectile, or Impact (such as a thrown Fire/Ice Totem, gem skull, or buff entity) whose spawner/owner chain was captured...
- `ImpactId { get; } -> uint` — Triggering ImpactInstance id when spawned from an Impact (`0` for actor sequence spawns).
- `Involves(EntityId entity) -> bool` — True when `entity` is the spawned entity, its spawner, or its owner player.
- `Item { get; } -> ItemId` — Triggering item id (thrown consumable, staff spell, arrow, weapon, or socketed gem) when known; `ItemId.None` otherwise.
- `OwnerPlayer { get; } -> EntityId` — Transitive owning player resolved up the spawn and impact chain (`EntityId.None` when spawned by a non-player actor...
- `ProgramId { get; } -> uint` — FNV-1a of the triggering Impact program GUID when known (`0` otherwise).
- `SkillId { get; } -> uint` — Skill node id from `SkillIdComponent` when known (`0` otherwise).
- `Spawned { get; } -> EntityId` — Newly created entity.
- `Spawner { get; } -> EntityId` — Immediate entity that triggered the spawn (e.g., player, thrown projectile, totem, or gem impact).
- `Step { get; } -> ulong` — Server step counter when the spawn ran.
- `Template { get; } -> Guid` — Spawned entity's template GUID (`Guid.Empty` if unavailable).
- `TemplateName { get; } -> string?` — Template debug name if known; null otherwise.

## EntitySpawnedEvent — Kiln.Spawn created an entity (for any mod).
- `Amount { get; } -> int` — Item pickups: how many items the pickup holds.
- `Entity { get; } -> EntityId` — The new entity.
- `ItemId { get; } -> uint` — Item pickups: the game's item id and the amount.
- `Kind { get; } -> SpawnedKind` — Whether a template or an item pickup was spawned.
- `Origin { get; } -> string` — Id of the mod that spawned it ("kiln" outside mod code).
- `Position { get; } -> WorldPosition` — Where it was spawned.
- `Tag { get; } -> string?` — The `SpawnOptions.Tag` the spawn was given, or null.
- `Template { get; } -> Guid?` — The template GUID when spawned by GUID; null when spawned by name (see `EntitySpawnedEvent.TemplateName`).
- `TemplateName { get; } -> string?` — The name given to the spawn call, when spawned by name.

## Spawn — Creates and destroys server-world entities from templates (creatures, item drops, props), and keeps a per-world list of what Kiln spawned so it can be removed again...
- `static Available { get; } -> bool` — True when the native service is loaded and usable on this game build (capability `kiln.spawn`; `Capabilities.Why`...
- `static CleanupTracked(string? tag = null, string? origin = null) -> CleanupResult` — Destroys tracked entities (all, or those with `tag` / spawned by `origin`) and drops records whose entity is gone.
- `static Destroy(EntityId entity) -> bool` — Destroys a non-player entity now (and drops its tracked record).
- `static DestroyIfAlive(EntityRef entity) -> bool` `0.2.2` — Destroys the entity `entity` was captured from, now (and drops its tracked record).
- `static Entity(Guid template, WorldPosition position, float yawDegrees = 0, SpawnOptions? options = null) -> Task<EntityId>` — Spawns a template by GUID (see `TemplateInfo.Id`).
- `static Entity(string template, WorldPosition position, float yawDegrees = 0, SpawnOptions? options = null) -> Task<EntityId>` — Spawns a template by name ("Enemy_Vukah_Melee"), display name ("Vukah") or GUID text at `position` (metres; placed...
- `static EntityCount { get; } -> int` — Number of entities in the server world right now.
- `static Exists(EntityId entity) -> bool` — Whether the entity exists right now.
- `static Find(Guid template, WorldPosition? near = null, double radius = 0, int max = 256) -> IReadOnlyList<EntityId>` — Entities of a template within `radius` metres of `near` (null: the whole world), nearest first.
- `static FindByName(string nameContains, WorldPosition? near = null, double radius = 0, int max = 256) -> IReadOnlyList<EntityId>` — Entities whose template name contains `nameContains` (case-insensitive).
- `static Group(string template, WorldPosition center, int count, double spread = 4, SpawnOptions? options = null) -> Task<IReadOnlyList<EntityId>>` — Spawns `count` (at least 1) copies on a circle of radius `spread` around `center` (the admin "spawn N enemies near a...
- `static Inspect(EntityId entity) -> EntityInfo?` — The entity's template and transform, or null when it does not exist.
- `static Item(uint itemId, int amount, WorldPosition position, int level = 0, SpawnOptions? options = null) -> Task<EntityId>` — Drops `amount` (1..65535) of an item (the game's ItemId, e.g. from kiln.items) as a loose pickup at `position`: the...
- `static ItemWithRarity(uint itemId, int amount, WorldPosition position, byte rarity, int level = 0, SpawnOptions? options = null) -> Task<EntityId>` `0.2.47` — Drops an item with an explicit rarity byte and level through the game's reflected pickup component.
- `static Lookup(string name) -> TemplateInfo?` — A template by name, display name or GUID text; null if unknown.
- `static OwnerPlayerOf(EntityId entity) -> EntityId` `0.2.51` — Resolves the transitive owning player of a game-spawned entity (totem, summon, skull, projectile, buff, or impact)...
- `static Refresh() -> int` — Re-checks the tracked list against the world now; returns how many are live.
- `static SpawnerOf(EntityId entity) -> EntityId` `0.2.51` — Returns the immediate entity that spawned `entity` (for example, a player, thrown projectile, totem, or gem impact)...
- `static SupportsComponents { get; } -> bool` — True when this kiln.spawn honours `SpawnOptions.Components` (capability `spawn.components`).
- `static Template(Guid id) -> TemplateInfo?` — A template by GUID; null if unknown.
- `static Templates { get; } -> IReadOnlyList<TemplateInfo>` — Every known template (the game's loaded templates plus Kiln's catalog), sorted by name.
- `static Tracked { get; } -> IReadOnlyList<TrackedEntity>` — What Kiln spawned in this world and has not removed yet (live or not found right now).
- `static TryEntity(Guid template, WorldPosition position, float yawDegrees = 0, SpawnOptions? options = null) -> SpawnResult` `0.2.2` — Spawns a template by GUID like `Spawn.Entity`, with the answer as a result (see `Spawn.TryEntity`).
- `static TryEntity(string template, WorldPosition position, float yawDegrees = 0, SpawnOptions? options = null) -> SpawnResult` `0.2.2` — Spawns a template like `Spawn.Entity` and reports the engine's refusal as a result instead of a `SpawnException`...
- `static TryItem(ItemId item, int amount, WorldPosition position, int level = 0, SpawnOptions? options = null) -> SpawnResult` `0.2.2` — Drops an item like `Spawn.Item`, named by its `ItemId`, with the answer as a result (see `Spawn.TryEntity`).
- `static WorldKey { get; } -> string?` — The world the tracked list belongs to (the world GUID from the save), or null.
- `static WorldRunning { get; } -> bool` — The question for the row `spawn.world`: true once the server world runs (its save is loaded).

## SpawnComponent — An extra component for `SpawnOptions.Components`: the engine copies `SpawnComponent.Data` into the new entity as component `SpawnComponent.Hash` (overriding the...
- `SpawnComponent(uint Hash, byte[] Data)`
- `Data { get; init; } -> byte[]` — The component's bytes; the length must equal the engine's component size, else the engine refuses the spawn...
- `Hash { get; init; } -> uint` — The component's qualified hash, FNV-1a-32 of `"keen::ecs::<Name>"` (`SpawnComponent.Of` computes it).
- `static HashOf(string name) -> uint` — FNV-1a-32 of `"keen::ecs::<name>"` (a name with "::" is hashed as given).
- `static Of(string name, byte[] data) -> SpawnComponent` — A component by name (`"Faction"` or `"keen::ecs::Faction"`).
- `static Of<T>(string name, T value) -> SpawnComponent` — A component from an unmanaged value (its bytes, e.g. a struct that mirrors the engine's layout).

## SpawnedKind — What an `EntitySpawnedEvent` spawned.
enum: Entity, Item

## SpawnException — The game (or Kiln) refused a spawn; `SpawnException.Code` is the native result code.
- `SpawnException(string message, int code)`
- `Code { get; } -> int` — The native result code: 1 invalid argument, 2 unknown template or entity, any other value means the engine refused...

## SpawnFlags — Spawn behaviour switches.
enum: None, NoTrack, Transient, AllowUnknown

## SpawnOptions — Optional spawn settings.
- `Components { get; init; } -> IReadOnlyList<SpawnComponent>?` — Extra components given to the engine with the spawn (at most 64; one value per component).
- `Flags { get; init; } -> SpawnFlags` — The `SpawnFlags` switches; none by default.
- `Level { get; init; } -> int` — > 0: the entity's level (OverrideLevel).
- `Tag { get; init; } -> string?` — Label stored with the tracked record (cleanup can select by it), e.g. "admin" or "raids".

## SpawnResult `0.2.2` — The answer to `Spawn.TryEntity` and `Spawn.TryItem`: the new entity, or why the game (or kiln.spawn) refused.
- `SpawnResult(bool Ok, EntityRef Entity, string? Reason, int Code)`
- `Code { get; init; } -> int` — The native result code: 0 when `SpawnResult.Ok`, else the code a `SpawnException` would carry (2 unknown template, 1...
- `Entity { get; init; } -> EntityRef` — The new entity with its serial, so a stale id is noticed later (`EntityRef.IsAlive`); `EntityRef.None` when refused.
- `Ok { get; init; } -> bool` — True when the entity was created.
- `Reason { get; init; } -> string?` — Null when `SpawnResult.Ok`; else why: an unknown template, an invalid position or request, or the engine's refusal...

## TemplateInfo — A spawnable template: GUID (game byte order = `Guid.ToByteArray`), name and kind.
- `TemplateInfo(Guid Id, string Name, string DisplayName, TemplateKind Kind, bool Shipped, bool LoadedByGame, bool? NeverSaved = null, bool Expires = false)`
- `DisplayName { get; init; } -> string` — The name players see, never null or empty (since 0.2.0-dev.31.35; before, Kiln's catalog name or ""): Kiln's catalog...
- `DisplayNameSource { get; } -> DisplayNameSource` `0.2.32` — Where `TemplateInfo.DisplayName` comes from: `DisplayNameSource.Catalog` or `DisplayNameSource.Derived`.
- `Expires { get; init; } -> bool` — The template has a LifeTime: the game removes its entities after a while.
- `Family { get; init; } -> string` `0.2.46` — The family the game itself files the template under, by the name the running build gives it (`"Container"`...
- `Id { get; init; } -> Guid` — The template GUID.
- `Kind { get; init; } -> TemplateKind` — What it is, judged from the name.
- `LoadedByGame { get; init; } -> bool` — Loaded by the running server (spawnable).
- `Name { get; init; } -> string` — The engine's template name ("Enemy_Vukah_Melee").
- `NeverSaved { get; init; } -> bool?` — The template carries the game's DoNotSave tag: its entities never reach the save (null: unknown on this build).
- `Shipped { get; init; } -> bool` — Listed in Kiln's shipped catalog.

## TemplateKind — What a template is, judged from its name.
enum: Unknown, Creature, Pickup, Prop, Npc, Other

## TrackedEntity — An entity Kiln spawned in this world (kept in `kiln/data/spawn/<world>.json`).
- `TrackedEntity(ulong Serial, EntityId Entity, Guid Template, string TemplateName, WorldPosition Position, WorldPosition SpawnPosition, DateTimeOffset SpawnedAt, bool IsLive, SpawnFlags Flags, string Tag, string Origin)`
- `DisplayName { get; } -> string` `0.2.32` — The name players see for what was spawned, never null or empty (since 0.2.0-dev.31.35): its template's...
- `DisplayNameSource { get; } -> DisplayNameSource` `0.2.32` — Where `TrackedEntity.DisplayName` comes from.
- `Entity { get; init; } -> EntityId` — The entity's current id; 0 (`EntityId.None`) when it is not found in the world right now.
- `Flags { get; init; } -> SpawnFlags` — The `SpawnFlags` the spawn was made with.
- `IsLive { get; init; } -> bool` — True when the entity exists in the world now; false when the record is missing its entity (gone, not saved, or not...
- `Origin { get; init; } -> string` — The id of the mod that spawned it.
- `Position { get; init; } -> WorldPosition` — Its last known position.
- `Serial { get; init; } -> ulong` — Kiln's id for the record, stable across restarts (unlike `Entity`).
- `SpawnedAt { get; init; } -> DateTimeOffset` — When it was spawned (UTC, to the second).
- `SpawnPosition { get; init; } -> WorldPosition` — Where it was spawned.
- `Tag { get; init; } -> string` — The `SpawnOptions.Tag` of the spawn, or "".
- `Template { get; init; } -> Guid` — The template GUID it was spawned from.
- `TemplateName { get; init; } -> string` — The template's engine name.
