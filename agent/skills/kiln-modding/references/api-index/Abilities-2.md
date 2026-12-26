# Abilities (Kiln.Abilities): part 2 of 3

## GemCraftingEvent `0.2.5` — A player is about to run a forge action: socket, unsocket, upgrade or recycle a gem at a Shroud Forge.
- `GemCraftingEvent(EntityId player, EntityId forge, GemCraftAction action, ItemInstanceRef carrier, ItemInstanceRef gem, int gemLevel, GemCost cost, GemCost yield, uint version)` — Makes the event (Kiln posts it; a mod has no reason to).
- `Action { get; } -> GemCraftAction` — What the player asked for.
- `Carrier { get; } -> ItemInstanceRef` — The item with the socket; none for a loose gem (Upgrade, Recycle).
- `Cost { get; } -> GemCost` — What the game will charge the player (the game's own cost function, with this forge); nothing for Recycle.
- `Forge { get; } -> EntityId` — The forge the player uses.
- `Gem { get; } -> ItemInstanceRef` — The gem.
- `GemLevel { get; } -> int` — The gem's level now.
- `Involves(EntityId entity) -> bool` — Whether the event is about `entity`: the player, the forge, the carrier or the gem.
- `Player { get; } -> EntityId` — The player.
- `Version { get; } -> uint` — The version of the player's input (one action of one player).
- `Yield { get; } -> GemCost` — Recycle: the essence the game will give; nothing for the other actions.

## GemCraftOptions `0.2.5` — Options of the forge actions (`Gems.Socket` and the others).
- `CarrierHolder { get; init; } -> EntityId` `0.2.7` — Where the carrier (the item with the socket) is: none (the default) for `GemCraftOptions.Holder`, else a container...
- `Cost { get; init; } -> GemCost?` — Null (the default): the game's cost, paid by the player in the forge's material.
- `GemHolder { get; init; } -> EntityId` `0.2.7` — Where the gem is (Socket; a loose gem for Upgrade and Recycle): none (the default) for `GemCraftOptions.Holder`...
- `Holder { get; init; } -> EntityId` — Where the carrier and the gem are: none (the default) for the player's own inventories, or an entity with an...
- `PayFrom { get; init; } -> GemPayer` `0.2.7` — Who pays the game's cost (Socket, Upgrade; Unsocket is free on this game build): the player (the default), a...
- `ReturnTo { get; init; } -> EntityId` `0.2.7` — Where an unsocketed gem (Unsocket) and Recycle's essence go: none (the default) for the player, else a container...

## GemCraftResult `0.2.5` — What a forge action did.
- `GemCraftResult(GemCraftStatus Status, GemCraftAction Action, EntityId Player, EntityId Forge, ItemInstanceRef Carrier, ItemInstanceRef Gem, int LevelBefore, int LevelAfter, GemCost Paid, GemCost Received, string Message)`
- `Action { get; init; } -> GemCraftAction` — The action.
- `Carrier { get; init; } -> ItemInstanceRef` — The item with the socket; none for a loose gem.
- `Forge { get; init; } -> EntityId` — The forge; none for `Gems.ReturnSocketedGems`' forgeless return.
- `Gem { get; init; } -> ItemInstanceRef` — The gem.
- `LevelAfter { get; init; } -> int` — After (Upgrade: one more; Recycle: 0).
- `LevelBefore { get; init; } -> int` — The gem's level before.
- `Message { get; init; } -> string` — Why, for anything but `GemCraftStatus.Done`; a note otherwise (may be empty).
- `Ok { get; } -> bool` — True when the action happened.
- `Paid { get; init; } -> GemCost` — What the player paid.
- `Player { get; init; } -> EntityId` — The player it ran for.
- `Reason { get; } -> string?` — Why it did not happen; null when `GemCraftResult.Ok`.
- `Received { get; init; } -> GemCost` — What the player got (Recycle).
- `Status { get; init; } -> GemCraftStatus` — The outcome.

## GemCraftStatus `0.2.5` — How a forge action ended.
enum: Done, Refused, NotEnough, NoForge, NotFound, NoRoom, MaxLevel, Canceled, Unavailable, Dropped, Occupied

## GemDamageEvent `0.2.51` — Post-mitigation health loss caused by a gem effect (`GemDamageEvent.Amount` > 0).
- `Amount { get; } -> int` — Actual health lost by the target (always > 0).
- `Attribution { get; } -> GemAttribution` — The full attribution record (wearer, socketed gem, kind, origin entity, display name).
- `DamageByType { get; } -> DamageAmounts` — Post-mitigation breakdown by damage type when available (scaled to `GemDamageEvent.Amount`), or unattributed.
- `DisplayName { get; } -> string` — Readable display name of the gem (never null).
- `Flags { get; } -> HitFlags` — Engine hit flags of the underlying damage event.
- `Gem { get; } -> EquippedGem` — The socketed gem and slot metadata.
- `ImpactId { get; } -> uint` — Native or Kiln impact identifier (0 when unavailable).
- `Info { get; } -> GemInfo?` — Static catalog details of the gem, or null when unknown locally.
- `Involves(EntityId entity) -> bool` — For event filters (`EventFilter`): the wearer, target, or origin entity.
- `KillingBlow { get; } -> bool` — True when this hit took the target from above 0 health to 0 or below.
- `Kind { get; } -> GemDamageKind` — How the gem caused this hit.
- `Lethal { get; } -> bool` — True when this hit killed the target (including builds reporting lethal without `HitFlags.KillingBlow`).
- `Origin { get; } -> CombatOrigin` — Whether the underlying hit came from the game engine or `Combat`.
- `OriginEntity { get; } -> EntityId` — The direct gem impact, buff entity, spawned hazard, or summoned creature behind the hit.
- `Player { get; } -> EntityId` — The player wearing the gem.
- `Step { get; } -> ulong` — Simulation step in which the hit landed.
- `Target { get; } -> EntityId` — The entity that lost health.

## GemDamageKind `0.2.51` — How a gem effect produced a hit (`GemAttribution` and `GemDamageEvent`).
enum: Direct, Buff, Spawned, Summon, ModHandler

## GemDefinition `0.2.5` — A new gem for `Gems.Register`: a clone of a gem item (`GemDefinition.BaseOn`) with its own GUID, texts, icon, rarity and level range, and an effect: the base's...
- `BaseOn { get; init; } -> string` — The gem to clone: a game gem's debug name (`T1_Gem_GemOfBleeding`), `"0x..."` id or GUID.
- `Configs { get; init; } -> Dictionary<string, object>` — The gem's config values (its ItemInfo `impactValues`), as kiln.gamedata's item paths take them: key = a config alias...
- `Description { get; init; } -> string?` — The tooltip description (every language).
- `DisplayName { get; init; } -> string?` — The name players see (every language).
- `Guid { get; init; } -> Guid?` — The gem item's fixed GUID (saves keep its id, FNV-1a of the GUID: never change it once released).
- `Icon { get; init; } -> string?` — The icon: a PNG file of the mod (`"icons/frostbite.png"`), `"item:<name>"` or an item GUID.
- `Id { get; init; } -> string` — `"<modid>:<name>"` with the registering mod's id, unique among the registered gems.
- `LevelMax { get; init; } -> int?` — The highest level (1..105), what an upgrade at a forge can reach (the forge's own cap still applies).
- `LevelMin { get; init; } -> int?` — The level a new gem has (1..105).
- `Name { get; init; } -> string?` — The item's debug name (`A-Z a-z 0-9 _ - .`).
- `OnTrigger { get; init; } -> Action<GemTriggerContext>?` — The C# effect, on the server's tick thread, the Pre after the game's step that had the hit, as the gem's mod (its...
- `Program { get; init; } -> Guid?` — A loaded Impact program for the gem's effect: another gem's, a perk's, or one the mod cooked with tools/impact and...
- `Rarity { get; init; } -> ItemRarity?` — The rarity.
- `Texts { get; init; } -> Dictionary<string, ItemTexts>` — Texts per language (`"en"`, `"de"`, ...), as kiln.content's item texts.
- `Trigger { get; init; } -> GemTrigger?` — A Kiln trigger program for the effect: the gem calls `GemDefinition.OnTrigger`.

## GemForgeOpenedEvent `0.2.7` — A player's game has the Shroud Forge screen open (a Kiln client told the server): posted when it opens, every 5 s while it stays open, and right after the player used...
- `Forge { get; } -> EntityId` — The nearest Shroud Forge within 12 m of the player; none when Kiln found none.
- `Involves(EntityId entity) -> bool` — Whether the event is about `entity`: the player or the forge.
- `Player { get; } -> EntityId` — The player.
- `Refresh { get; } -> bool` — False when the screen just opened; true for the 5-second refresh and after an action on an offered gem.

## GemHandle `0.2.5` — A gem registration (`Gems.Register`): `GemHandle.Ok`, or why it was refused.
- `Definition { get; } -> GemDefinition` — The definition.
- `Dispose() -> void` — Stops the handler and drops the registration (the item stays until the server restarts).
- `Guid { get; } -> Guid` — The gem item's GUID.
- `Item { get; } -> ItemId` — The gem item (FNV-1a of `GemHandle.Guid`).
- `Name { get; } -> string` — The gem item's debug name.
- `Ok { get; } -> bool` — True when the gem was registered.
- `Reason { get; } -> string?` — Why not; null when `GemHandle.Ok`.

## GemImpactSlot `0.2.5` — The game's equipment impact slots: a socketed gem runs from the item in any of them.
enum: Held, Shield, Head, Chest, Hands, Legs, Feet, Ring1, Ring2, Ammo, Spell

## GemInfo `0.2.5` — A gem item definition (category WeaponGem) from the catalog: the game's own gems and any mod's.
- `GemInfo(ItemId Item, string Name, string? DisplayName, ItemRarity Rarity, int LevelMin, int LevelMax, Guid Program, IReadOnlyDictionary<uint, GemConfigValue> Configs, bool FromMod)`
- `Configs { get; init; } -> IReadOnlyDictionary<uint, GemConfigValue>` — The program's config values by config id (the gem's `impactValues`).
- `DisplayName { get; init; } -> string?` — The name players see, never null or empty (since 0.2.0-dev.31.35; before, the English or the mod's name, else null)...
- `DisplayNameSource { get; } -> DisplayNameSource` `0.2.32` — Where `GemInfo.DisplayName` comes from.
- `FromMod { get; init; } -> bool` — True for a gem a mod defined: a mod's own item, or a clone of a game item.
- `Item { get; init; } -> ItemId` — The gem's item id.
- `LevelMax { get; init; } -> int` — The highest level the gem can reach (the high end of the item's level range).
- `LevelMin { get; init; } -> int` — The level a new gem has (the low end of the item's level range).
- `Name { get; init; } -> string` — The item's name.
- `Program { get; init; } -> Guid` — The Impact program the gem runs; empty when it is not known.
- `Rarity { get; init; } -> ItemRarity` — The item's rarity.

## GemPayer `0.2.7` — Who pays a forge action's cost (`GemCraftOptions.PayFrom`, `GemSourceOptions.PayFrom`): the player (the default), a container your mod vouches for, or the base's...
- `static BaseStorage { get; } -> GemPayer` — The base's crafting-stock containers pay.
- `Container { get; } -> EntityId` — The paying container (`GemPayerKind.Container`); none otherwise.
- `Equals(GemPayer other) -> bool`
- `static From(EntityId container) -> GemPayer` — One container pays (a chest your mod vouches for).
- `IsPlayer { get; } -> bool` — True for the player (the game's own payment).
- `Kind { get; } -> GemPayerKind` — Which payer.
- `static operator !=(GemPayer left, GemPayer right) -> bool`
- `static operator ==(GemPayer left, GemPayer right) -> bool`
- `static Player { get; } -> GemPayer` — The player pays, as the game does (the default).
- `static PlayerThenBaseStorage { get; } -> GemPayer` — The player pays what it can, the base's crafting-stock containers the rest.

## GemPayerKind `0.2.7` — Who pays a forge action's cost (`GemPayer`).
enum: Player, Container, BaseStorage, PlayerThenBaseStorage

## GemReturned `0.2.5` — One gem `Gems.ReturnSocketedGems` took out of a non-weapon socket (or could not).
- `GemReturned(ItemInstanceRef Carrier, ItemId Gem, int Level, bool Returned, string? Reason)`
- `Carrier { get; init; } -> ItemInstanceRef` — The ring, armour piece, shield or other gear that held it.
- `Gem { get; init; } -> ItemId` — The gem item.
- `Level { get; init; } -> int` — The gem's level.
- `Reason { get; init; } -> string?` — Why not, when `Returned` is false.
- `Returned { get; init; } -> bool` — True when the gem is in the owner's inventory now.

## Gems `0.2.5` — Enshrouded's gems for mods: the catalog, the gems a player's equipment runs, sockets, new gems with their own effects (`Register`), the forge's actions and gem...
- `static AddSocket(ItemInstanceRef item) -> Task<GemSocketResult>` — Gives an existing piece of gear without a socket an empty one: the game cannot add a component to an item entity, so...
- `static AllowSockets(GemSocketKinds kinds, double rollChance = 0) -> GemSocketsSetup` — Lets gear of `kinds` hold a gem, for as long as the calling mod is loaded (a later call replaces this mod's...
- `static Attribute(EntityDamagedEvent hit) -> GemAttribution?` `0.2.51` — Resolves which player and gem caused a post-mitigation hit (`EntityDamagedEvent`), or null when not gem-attributed.
- `static Attribute(EntityHurtEvent hit) -> GemAttribution?` `0.2.51` — Resolves which player and gem caused a pre-mitigation hit (`EntityHurtEvent`), or null when not gem-attributed.
- `static Attribute(in DamageCalculation hit) -> GemAttribution?` `0.2.51` — Resolves which player and gem caused a `DamageCalculation` hit (safe inside `Combat.OnDamageCalculated` worker...
- `static AttributeClientImpact(uint impactId) -> GemAttribution?` `0.2.51` — Looks up gem attribution for a native or Kiln `impactId` on a joined client (populated by the `kiln:gemdmg` relay...
- `static AttributeEntity(EntityId entity) -> GemAttribution?` `0.2.51` — Resolves gem attribution for an impact entity, tracked buff entity, spawned hazard, or summoned creature, preserving...
- `static AttributeHit(EntityId attacker, EntityId source, uint impactId) -> GemAttribution?` `0.2.51` — Resolves gem attribution from hit identifiers (`attacker`, `source`, `impactId`), or null when unknown.
- `static BeginAttribution(GemTriggerContext context) -> IDisposable` `0.2.51` — Opens an attribution scope for `context` until the returned handle is disposed, preserving...
- `static Catalog { get; } -> IReadOnlyList<GemInfo>` — Every gem item: the game's and those mods added (items of category `ItemCategory.WeaponGem`), with the program and...
- `static ClientDamageAttributionEnabled { get; } -> bool` `0.2.71` — True once `Gems.EnableClientDamageAttribution` ran in this process (any mod's call; it stays on).
- `const CraftCapability = "gems.craft" -> string` — The capability row of the forge actions and their events.
- `static EnableClientDamageAttribution() -> void` `0.2.51` — Opts a joined Kiln client into `kiln:gemdmg` attribution packets so `Gems.AttributeClientImpact` stays populated...
- `static Equipped(EntityId player) -> IReadOnlyList<EquippedGem>` — The gems whose effects run for a player now, one per equipment impact slot with a socketed gem (the held item...
- `static Get(ItemId gem) -> GemInfo?` — One gem item's definition, or null when the item is not a gem.
- `static OfferChestGems(EntityId player, EntityId holder, GemSourceOptions? options = null) -> GemSourceOffer` `0.2.7` — Offers the loose gems in `holder` (a container your mod lets the player use) to `player` at the Shroud Forge: on the...
- `const PayersCapability = "gems.payers" -> string` `0.2.7` — The capability row of payers and returns other than the player (`GemCraftOptions.PayFrom`...
- `static Recycle(EntityId player, ItemInstanceRef gemOrCarrier, EntityId forge, GemCraftOptions? options = null) -> Task<GemCraftResult>` — Destroys a gem for the forge's essence, as the player's own Recycle at `forge` does (the amount by the gem's level...
- `static Register(GemDefinition definition) -> GemHandle` — Registers a new gem: a gem item cloned from `GemDefinition.BaseOn` through kiln.content (its own GUID, texts, icon...
- `static ReturnSocketedGems(EntityId owner) -> Task<IReadOnlyList<GemReturned>>` — The uninstall path: takes every gem out of the non-weapon gear of `owner`'s inventories (worn included) and puts it...
- `static Socket(EntityId player, ItemInstanceRef carrier, ItemInstanceRef gem, EntityId forge, GemCraftOptions? options = null) -> Task<GemCraftResult>` — Puts `gem` into the empty socket of `carrier`, as the player's own Insert at `forge` does: the game's action with...
- `static Socket(ItemInstanceRef carrier) -> SocketedGem?` — The gem in an item's socket, or null when it has no socket, the socket is empty, or the item is gone.
- `static SocketKinds { get; } -> GemSocketKinds` — The kinds any mod allows sockets on now (this side).
- `const SocketsCapability = "gems.sockets" -> string` — The capability row of sockets on other gear: on a server the createPide hook's...
- `const SourcesCapability = "gems.sources" -> string` `0.2.7` — The capability row of the offered chest gems (`Gems.OfferChestGems`, `GemForgeOpenedEvent`).
- `static Unsocket(EntityId player, ItemInstanceRef carrier, EntityId forge, GemCraftOptions? options = null) -> Task<GemCraftResult>` — Takes the gem out of `carrier`'s socket into `player`'s backpack, as the player's own Remove at `forge` does (the...
- `static Upgrade(EntityId player, ItemInstanceRef gemOrCarrier, EntityId forge, GemCraftOptions? options = null) -> Task<GemCraftResult>` — Raises a gem's level by one, as the player's own Upgrade at `forge` does: the game's cost in the forge's material...
- `static WithAttribution(GemTriggerContext context, Action action) -> void` `0.2.51` — Runs `action` with gem attribution for `context` active so delayed or follow-up `Combat.Damage` /...
- `static WithdrawChestGems(EntityId player, EntityId holder = default(EntityId)) -> int` `0.2.7` — Withdraws your mod's offers to `player` in `holder` (none: every container).

## GemSocketChange `0.2.5` — What happened to a socket (`GemSocketChangedEvent`).
enum: Socketed, Unsocketed, LevelChanged, Removed

## GemSocketChangedEvent `0.2.5` — A gem socket of one of a player's items changed: socketed, unsocketed, upgraded or removed, however it happened (the Gem Forge, a mod, a command).
- `After { get; } -> SocketedGem?` — The socket's gem now (null: empty, or the carrier is gone).
- `Before { get; } -> SocketedGem?` — The socket's gem before (null: empty).
- `Carrier { get; } -> ItemInstanceRef` — The item with the socket.
- `Change { get; } -> GemSocketChange` — What happened.
- `Involves(EntityId entity) -> bool` — Whether the event is about `entity` (the owner or the carrier's item entity).
- `Owner { get; } -> EntityId` — The player whose item it is.
- `Step { get; } -> ulong` — The step Kiln saw it in.

## GemSocketKinds `0.2.5` — Kinds of gear, besides weapons, that may hold a gem (`Gems.AllowSockets`).
enum: None, Rings, Armour, Shields, OtherGear, All

## GemSocketResult `0.2.5` — The outcome of `Gems.AddSocket`.
- `GemSocketResult(GemSocketStatus Status, ItemInstanceRef Before, ItemInstanceRef After, string Reason)`
- `After { get; init; } -> ItemInstanceRef` — With `GemSocketStatus.Done` or `GemSocketStatus.Incomplete`: the new item (a new item entity in the same slot; the...
- `Before { get; init; } -> ItemInstanceRef` — The item asked for.
- `Missing { get; init; } -> IReadOnlyList<string>` — With `GemSocketStatus.Incomplete`: what the new item lacks, one entry each (`"a socket"`, `"level 34 (it has 30)"`...
- `Reason { get; init; } -> string` — Why, in words, for anything but Done; "" for Done.
- `Status { get; init; } -> GemSocketStatus` — What happened.
- `Succeeded { get; } -> bool` — True when the new item has its socket and everything a re-creation keeps (read back).

## GemSocketsSetup `0.2.5` — What `Gems.AllowSockets` set up on this side.
- `GemSocketsSetup(GemSocketKinds Kinds, bool Server, string? ServerReason, bool ForgeLists, string? ForgeReason)`
- `ForgeLists { get; init; } -> bool` — The client part works here: the Gem Forge lists show gear of these kinds that has a socket.
- `ForgeReason { get; init; } -> string?` — Why not, when `ForgeLists` is false (a dedicated server has no forge screen).
- `Kinds { get; init; } -> GemSocketKinds` — The kinds this mod allows now (the union over mods is `Gems.SocketKinds`).
- `Server { get; init; } -> bool` — The server part works here: `Gear.GemSlot`, `Gems.AddSocket`, the rolls and data packs' `gemSlotOverride` on these...
- `ServerReason { get; init; } -> string?` — Why not, when `Server` is false (a game client without a server world, an older Kiln, an unknown game build).

## GemSocketStatus `0.2.5` — The outcome of `Gems.AddSocket`.
enum: Done, AlreadyHasSocket, KindNotAllowed, Equipped, NotFound, NotGear, Refused, Unavailable, Incomplete

## GemSourceOffer `0.2.7` — What `Gems.OfferChestGems` did.
- `GemSourceOffer(EntityId Player, EntityId Holder, IReadOnlyList<OfferedGem> Gems, string? Refusal)`
- `Gems { get; init; } -> IReadOnlyList<OfferedGem>` — The gems offered (loose gems of the container, at most 256 per player).
- `Holder { get; init; } -> EntityId` — The container.
- `Ok { get; } -> bool` — True when the offer was taken (possibly of no gems).
- `Player { get; init; } -> EntityId` — The player.
- `Refusal { get; init; } -> string?` — Why nothing was offered; null when it worked (an empty list is fine: no gems there).

## GemSourceOptions `0.2.7` — Options of `Gems.OfferChestGems`.
- `Lifetime { get; init; } -> TimeSpan` — How long the offer is good for, real time (default 30 s; 1 ms to 120 s).
- `PayFrom { get; init; } -> GemPayer` — Who pays when the player inserts or upgrades an offered gem (default: the player).
- `ReturnTo { get; init; } -> EntityId` — Where Recycle's essence goes when the player recycles an offered gem: none (the default) for the player, else a...

## GemTrigger `0.2.5` — When a gem's C# handler runs: `GemTrigger.OnHit`, `GemTrigger.OnKill`, `GemTrigger.OnBackstab`, `GemTrigger.OnHitTaken`, `GemTrigger.Passive`.
- `EnemiesOnly { get; } -> bool` — Only when the other side of the hit is an enemy faction (the game's own gems' "all enemies" mask: creatures, not...
- `Interval { get; } -> TimeSpan` — `GemTriggerKind.Passive`: how often the handler runs while the gem is worn.
- `Kind { get; } -> GemTriggerKind` — The trigger program this gem runs.
- `static OnBackstab(bool enemiesOnly = true) -> GemTrigger` — Each backstab the wearer lands.
- `static OnHit(bool crit = false, bool enemiesOnly = true) -> GemTrigger` — Each hit the wearer lands; with `crit` only critical hits.
- `static OnHitTaken(bool enemiesOnly = true) -> GemTrigger` — Each hit the wearer takes; `enemiesOnly`: only from an enemy faction.
- `static OnKill(bool enemiesOnly = true) -> GemTrigger` — Each killing blow the wearer lands.
- `static Passive(TimeSpan interval) -> GemTrigger` — Every `interval` while the gem is worn (at least `GemTrigger.PassiveStep`, at most one hour; it runs on the...
- `static readonly PassiveStep -> TimeSpan` — The shortest `GemTrigger.Passive` interval: the passive program's own step (250 ms).

## GemTriggerContext `0.2.5` — One trigger of a registered gem: who wore it, the hit, the gem and where it is socketed.
- `Backstab { get; } -> bool` — A backstab.
- `Blocked { get; } -> bool` — The hit was blocked.
- `Carrier { get; } -> ItemInstanceRef` — The item the gem is socketed in.
- `Crit { get; } -> bool` — A critical hit.
- `Damage { get; } -> int` — The health the hit took from its target (0: none, or it healed).
- `Definition { get; } -> GemDefinition` — The gem's definition.
- `Gem { get; } -> ItemId` — The gem item.
- `HealthChange { get; } -> int` — The target's health change of the hit as the game recorded it (negative: damage).
- `Impact { get; } -> EntityId` — The gem's impact entity (the running trigger program).
- `KillingBlow { get; } -> bool` — The hit killed its target.
- `Level { get; } -> int` — The gem's level (1..105): scale effects with it.
- `OtherIsEnemy { get; } -> bool` — The other side is of an enemy faction.
- `Player { get; } -> EntityId` — The wearer (a player).
- `Position { get; } -> WorldPosition` — Where the hit landed (the wearer's position is not sent for `GemTriggerKind.Passive`: 0).
- `Slot { get; } -> GemImpactSlot` — The equipment slot whose item carries the gem.
- `Source { get; } -> EntityId` — The hit's direct source (a projectile, an explosion, the attacker).
- `Step { get; } -> ulong` — The game's step of the signal.
- `Target { get; } -> EntityId` — The other side: the one hit (the target's root entity), for `GemTriggerKind.HitTaken` the attacker's root; none for...
- `TargetPart { get; } -> EntityId` — The entity the hit struck (a part of `GemTriggerContext.Target`, or the target itself); for...
- `Trigger { get; } -> GemTriggerKind` — What happened.
- `Weapon { get; } -> EntityId` — The weapon entity of the hit (none for some hits).

## GemTriggeredEvent `0.2.5` — A socketed gem did something: its impact program ran applyDamage, applyBuff or spawnEntity (or a native passed to `Natives.Observe`).
- `Gem { get; } -> EquippedGem` — The gem: its impact slot, carrier, gem item and level, and the gem impact's entity.
- `Info { get; } -> GemInfo?` — The gem's definition (`Gems.Get`; null when the catalog does not know it).
- `Involves(EntityId entity) -> bool` — Whether the event is about `entity` (the player or the target).
- `Native { get; } -> ImpactNativeEvent` — What the gem did: an `ImpactDamageEvent`, `ImpactBuffEvent`, `ImpactSpawnEvent` or another observed native.
- `Player { get; } -> EntityId` — The player whose gem it is.
- `Step { get; } -> ulong` — The step the native ran in.
- `Target { get; } -> EntityId` — Whom it did it to: the damage's or buff's target, the spawned entity; none for another native.

## GemTriggerKind `0.2.5` — What sets off a gem's C# handler (`GemDefinition.OnTrigger`).
enum: Hit, Crit, Kill, Backstab, HitTaken, Passive

## GrantOptions `0.2.36` — How `Abilities.GrantBuffWith` grants a buff: `Abilities.GrantBuff`'s source, and options of its own.
- `EndAtRejoin { get; init; } -> bool` — The buff also goes at the player's next join (Living Legends, PR #47 review).
- `Source { get; init; } -> EntityId` — The impact's root (credit, faction checks), as GrantBuff's `source`; none: the target.

## HarvestDrops `0.2.77` — What a harvesting hit pays (`HarvestHit.Drops`).
enum: Normal, None

## HarvestHit `0.2.77` — Who strikes and what the strike pays, for `Harvesting.HitWith`.
- `By { get; init; } -> EntityId` — Who strikes: a player (the harvest is theirs, as with `Harvesting.Hit`), a creature (a mod's own too), or...
- `Drops { get; init; } -> HarvestDrops` — What the hit pays: the game's own drops (the default), or nothing.

## Harvesting `0.2.45` — One harvesting hit on one plant, bush, tree, rock or ore vein, credited to a player, so the game makes its own drops: the node's yield, the player's skill bonuses...
- `const Capability = "abilities.harvest" -> string` — The capability row of `Harvesting.Hit`, `Harvesting.HitWith` and `Harvesting.TargetOf`: `abilities.harvest`.
- `static Hit(EntityId entity, EntityId player) -> HarvestResult` — Gives `entity` one harvesting hit credited to `player`: the game makes the drops a player's hit makes (its yield...
- `static HitWith(EntityId entity, HarvestHit hit) -> HarvestResult` `0.2.77` — Gives `entity` one harvesting hit struck by a player, a creature or nobody, with the game's own drops or none: a...
- `static TargetOf(EntityId entity) -> HarvestResult` — What `Harvesting.Hit` would hit for `entity` now, without hitting: `HarvestResult.Ok` when it can be harvested, with...

## HarvestResource `0.2.45` — What a resource node gives when it is hit: the game's kind of gathered resource.
enum: Other, Wood, Stone

## HarvestResult `0.2.45` — The answer of `Harvesting.Hit`, `Harvesting.HitWith` or `Harvesting.TargetOf`: whether the entity was (or can be) harvested with a hit, which entity the hit lands on...
- `By { get; init; } -> EntityId` `0.2.77` — Who struck, as asked: the player, the creature, or `EntityId.None` for nobody (and from `Harvesting.TargetOf`).
- `DisplayName { get; init; } -> string` — The name players see for the target (or for `HarvestResult.Entity` when there is no target), never null or empty...
- `DisplayNameSource { get; init; } -> DisplayNameSource` — Where `HarvestResult.DisplayName` comes from.
- `Drops { get; init; } -> HarvestDrops` `0.2.77` — What the hit pays, as asked: `HarvestDrops.Normal` the game's own drops, `HarvestDrops.None` nothing.
- `Entity { get; } -> EntityId` — The entity you asked about.
- `Impact { get; init; } -> EntityId` — The short-lived impact entity that delivers the hit (`Harvesting.Hit`; it removes itself about a second later).
- `Ok { get; } -> bool` — True when the hit was sent to the game (`Harvesting.Hit`) or the entity can be harvested now (`Harvesting.TargetOf`).
- `Planted { get; init; } -> bool` — The target is a planted crop's growth stage: `HarvestResult.Entity` is the planted crop (its growth root), or the...
- `Reason { get; } -> string?` — Why not; null when `HarvestResult.Ok`.
- `Resource { get; init; } -> HarvestResource` — What the target gives when hit (the game's kind); `HarvestResource.Other` when there is no target.
- `Status { get; } -> HarvestStatus` — How it went.
- `Target { get; init; } -> EntityId` — The entity the hit lands on: `HarvestResult.Entity` itself for a plant, bush, tree, rock or ore vein, or a planted...
- `Template { get; init; } -> Guid?` — The target's template, when there is a target.
- `TemplateName { get; init; } -> string?` — The target's template name (the game's debug name), when there is a target.

## HarvestStatus `0.2.45` — How a `Harvesting.Hit` or a `Harvesting.TargetOf` went.
enum: Ok, NotHarvestable, NotLoaded, WrongSide, Unavailable, NotAPlayer

## HitCause `0.2.51` — Resolved source attribution for a hit (`Abilities.CauseOf`).
- `HitCause(EntityId OwnerPlayer, HitCauseKind Kind, ItemId Item, uint SkillId, uint ProgramId, string? TemplateName, string DisplayName, EntityId OriginEntity)`
- `DisplayName { get; init; } -> string` — Non-null player-readable label (item display name -> skill display name -> readable template name -> kind fallback).
- `Item { get; init; } -> ItemId` — Triggering weapon, spell, arrow, thrown totem/consumable, or gem item (`ItemId.None` when none).
- `Kind { get; init; } -> HitCauseKind` — Classification of what caused the hit.
- `OriginEntity { get; init; } -> EntityId` — Totem, summon, buff, or impact entity associated with the hit (`EntityId.None` if none).
- `OwnerPlayer { get; init; } -> EntityId` — Root player resolved transitively through summons, totems, projectiles, buffs, and impacts (`EntityId.None` when...
- `ProgramId { get; init; } -> uint` — FNV-1a of the Impact program GUID (`0` when unknown).
- `SkillId { get; init; } -> uint` — Skill node id from `SkillIdComponent` when `HitCause.Kind` is `HitCauseKind.Skill` (`0` otherwise).
- `TemplateName { get; init; } -> string?` — Specific template name captured along the entity/spawn chain, skipping generic wrappers such as `Generic_Empty` or...

## HitCauseKind `0.2.51` — Classification of how a hit or damage instance originated (`HitCause.Kind`).
enum: Unknown, Direct, Summon, DoT, Proc, Skill, Gem, Mod

## HitDealtOptions `0.2.56` — What `Abilities.OnHitDealtWhile` counts and does.
- `Attacks { get; init; } -> AttackCategories` — Only hits of these kinds count (`AttackCategories.Melee`, `Melee | Ranged`); none: every kind.
- `Consume { get; init; } -> bool` — True: the buff is taken off its holder (the game's own removeBuff) when its last hit is used: after...
- `CountKilnHits { get; init; } -> bool` — True: Kiln's own hits count too: `Combat.Damage` hits with the holder as attacker, and the hits of the building...
- `Hits { get; init; } -> int?` — How many hits each application of the buff gives: the next N hits its holder deals, then none until it is applied...
- `Targets { get; init; } -> TriggerTargets` `1.0.0` — Which targets count: everything (`TriggerTargets.All`, the default), creatures and players only...

## ImpactBuffEvent — applyBuff ran (args: 0 buff type, 1 target, 2 damage setup, 4 duration).
- `Buff { get; } -> Guid` — The buff type's GUID (argument 0); empty when it is not connected.
- `Duration { get; } -> TimeSpan` — The buff's duration (argument 4); zero when it is not connected.
- `Target { get; } -> EntityId` — The entity that gets the buff (argument 1).

## ImpactConfigIds — Config ids of the shared vocabulary (docs/re/abilities.md section 1) and the C++-read cost ids, for keys that are not program variable names.
- `const AttackCategory = 606890942 -> uint` — The config id of the shared `AttackCategory` variable.
- `const AttackMod = 2236524794 -> uint` — The config id of the shared `AttackMod` variable (the attack multiplier).
- `const BuffType = 1524311620 -> uint` — The config id of the shared `BuffType` variable (a buff GUID).
- `const Damage = 1921402148 -> uint` — The config id of the shared `Damage` variable (a `DamageSetup`).
- `const DamageScaleAttribute = 1395916278 -> uint` — The config id of the shared `DamageScaleAttribute` variable.
- `const Duration = 319426290 -> uint` — The config id of the shared `Duration` variable.
- `const FuelAmount = 3360236544 -> uint` — The config id the game's own code reads as the fuel amount when a PayUsageCost event pays.
- `const FuelCharges = 3919228920 -> uint` — The config id the game's own code reads as the fuel charges when a PayUsageCost event pays.
- `const HitReactionType = 2178607591 -> uint` — The config id of the shared `HitReactionType` variable.
- `const IgnoreConsecutiveHits = 3602621489 -> uint` — The config id of the shared `IgnoreConsecutiveHits` variable.
- `const ManaCost = 2938334926 -> uint` — The config id the game's own code reads as the mana cost when a PayUsageCost event pays.
- `const Material = 3205040191 -> uint` — The config id of the shared `Material` variable.
- `const NoiseRange = 2710833586 -> uint` — The config id of the shared `NoiseRange` variable.
- `static Parse(string key) -> uint` — "0x..." text or a known alias -> config id; 0 when neither.
- `const PostWaitTime = 2854198668 -> uint` — The config id of the shared `PostWaitTime` variable.
- `const PushBackStrength = 3844426053 -> uint` — The config id of the shared `PushBackStrength` variable.
- `const SpawnTemplate = 4138173901 -> uint` — The config id of the shared `SpawnTemplate` variable (a template GUID).
- `const SpawnTemplate2 = 699017590 -> uint` — The config id of the shared `SpawnTemplate2` variable (a template GUID).
- `const SpecialAbilityCost = 770044405 -> uint` — The config id the game's own code reads as the special-ability cost when a PayUsageCost event pays.
- `const StaminaCost = 1920827256 -> uint` — The config id the game's own code reads as the stamina cost when a PayUsageCost event pays.
- `const WaitTime = 3793439602 -> uint` — The config id of the shared `WaitTime` variable.

## ImpactConfigs — Config values for `Abilities.RunImpact` and `Abilities.RunProgram`: key = a variable alias or name of the program ("NoiseRange", "Damage1", "SpawnTemplate_Pre"), a...
- `ImpactConfigs()` — An empty set of config values; keys compare without regard to case.

## ImpactDamageEvent — applyDamage ran (args: 0 wasBlocked, 1 attacker/root, 2 target, 3 position, 6 AttackMod, 12 push-back, 13 hit reaction, 14 damage setup).
- `Attacker { get; } -> EntityId` — The attacker or root (argument 1).
- `AttackMod { get; } -> float` — The attack multiplier (argument 6); 1 when the call site passes none.
- `Blocked { get; } -> bool` — True when the hit was blocked (argument 0, wasBlocked).
- `Damage { get; } -> DamageSetup` — The damage setup (argument 14); default when it is not connected.
- `Position { get; } -> WorldPosition` — The position of the hit (argument 3); default when the argument holds none.
- `Target { get; } -> EntityId` — The target (argument 2).

## ImpactEndedEvent — An instance reported by `ImpactStartedEvent` or `ImpactStartingEvent` no longer exists (its program finished or its entity was destroyed).
- `Impact { get; } -> ImpactRef` — The instance that no longer exists.
- `Step { get; } -> ulong` — The step in which Kiln saw that it was gone.

## ImpactFate `0.2.56` — What the game can still do with an impact instance (`ImpactInstanceInfo.Fate`).
enum: Owned, Ending, Orphaned

## ImpactInstance — A live instance (tick thread: Pre/Post, handlers, OnLoad).
- `Alive { get; } -> bool` — Whether the instance still exists.
- `Find(string key) -> ImpactVariable?` — A variable by alias or debug name ("NoiseRange", "NoiseRange::value"), config id text ("0xa19409b2") or a known...
- `Find(uint configId) -> ImpactVariable?` — The variable bound to this config id; null when there is none (and for 0).
- `Flags { get; } -> uint?` — Instance flags (Initialized 1, Executed 2, Halt 8, Error 0x10, Destroy 0x40), or null when gone.
- `GetBool(string key) -> bool?` — A 1-byte variable read as a bool; null when there is none.
- `GetDamage(string key) -> DamageSetup?` — A 52-byte variable read as a `DamageSetup`; null when there is none.
- `GetFloat(string key) -> float?` — A 4-byte variable (`key` as for `ImpactInstance.Find`) read as a float; null when there is none.
- `GetGuid(string key) -> Guid?` — A 16-byte variable read as a GUID; null when there is none.
- `GetInt(string key) -> int?` — A 4-byte variable read as an int; null when there is none.
- `GetTime(string key) -> TimeSpan?` — An 8-byte variable read as engine time (int64 nanoseconds); null when there is none.
- `ImpactId { get; } -> uint` — The game's id of the instance.
- `Info() -> ImpactInstanceInfo?` `0.2.56` — A snapshot of the instance now (since 0.2.0-dev.32.37: `Impacts.Get`); null when it is gone.
- `Read(ImpactVariable v) -> byte[]?` — The variable's bytes now; null when the instance is gone or the read was refused.
- `Release() -> ImpactReleaseResult` `0.2.56` — Ends the instance through the game's end path when it is orphaned (since 0.2.0-dev.32.37: `Impacts.Release`); the...
- `Set(string key, object value) -> bool` — Sets a variable from a value (float, int, bool, TimeSpan, Guid, DamageSetup, byte[]), converted to the variable's type.
- `SetFloat(string key, float value) -> bool` — `ImpactInstance.Set` with a float.
- `SetInt(string key, int value) -> bool` — `ImpactInstance.Set` with an int.
- `Variables { get; } -> IReadOnlyList<ImpactVariable>` — The instance's variables (read once, then kept).
- `Write(ImpactVariable v, ReadOnlySpan<byte> bytes) -> bool` — Writes a variable.

## ImpactInstanceInfo `0.2.56` — A snapshot of one live impact instance of the server world (`Impacts.Live`, `Impacts.Get`, the impact events).
- `Age { get; } -> TimeSpan?` — How long it has existed; null when Kiln did not note its creation (made before Kiln watched the pool).
- `DisplayName { get; } -> string` — The name players would see for what made it, never null or empty: its template's name (`TemplateInfo.DisplayName`)...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `ImpactInstanceInfo.DisplayName` comes from.
- `Fate { get; } -> ImpactFate` — What the game can still do with it.
- `Flags { get; } -> uint` — The instance's flags: Initialized 1, Executed 2, Halt 8, Error 0x10, Destroy 0x40, ShutdownScheduled 0x80.
- `HasTemplate { get; } -> bool` — True when `ImpactInstanceInfo.Template` is known.
- `ImpactId { get; } -> uint` — The game's id of the instance (its generation in the top byte: a reused slot gets a new id).
- `Instance { get; } -> ImpactInstance` — The live handle of this instance (variables, `ImpactInstance.Release`).
- `IsOrphaned { get; } -> bool` — True when the game will never end it by itself.
- `OrphanedFor { get; } -> TimeSpan?` — How long it has been orphaned, as far as a track saw it; null when no track noted it.
- `Parent { get; } -> EntityId` — Its ImpactHierarchy parent; none when it has none or Kiln did not see it.
- `Program { get; } -> Guid` — Its program's GUID (`Guid.Empty` when this world's registry no longer has the program).
- `ProgramId { get; } -> uint` — Its program's id (FNV-1a of the program GUID's bytes).
- `Reason { get; } -> ImpactOrphanReason` — Why it is orphaned (`ImpactOrphanReason.None` unless `ImpactInstanceInfo.Fate` is `ImpactFate.Orphaned`).
- `Release() -> ImpactReleaseResult` — Ends it through the game's end path when it is an orphan whose entity is gone (`Impacts.Release`).
- `Root { get; } -> EntityId` — Its impact entity's ImpactHierarchy root: the attacker, caster or owner (the source); none when it has none or Kiln...
- `Self { get; } -> EntityId` — Its impact entity (the entity it runs on).
- `Target { get; } -> EntityId` — Its impact entity's target (keen::ecs::TargetEntity); none when it has none or Kiln did not see it.
- `Template { get; } -> Guid` — Its impact entity's template (the hit, projectile, zone or buff template), read while that entity lived...
- `TemplateName { get; } -> string` — The template's engine name ("Base_Melee_Hit"), or "" when the template is not known.
- `Tracked { get; } -> bool` — True when a track (any mod's) covers it.

## ImpactNativeAccess `0.2.4` — Generated code of `ImpactNativeAttribute` methods: typed views of a call's arguments, and the registration hand-over.
- `static Connected(ref NativeCall call, int i) -> bool` — Argument `i` is a variable (not 0, not a raw value).
- `static Context(ref NativeCall call) -> NativeContext` — The call as the method's `NativeContext`.
- `static Provide(Action register) -> void` — The generated module initializer of a mod's [ImpactNative] methods: `register` runs at Kiln's next service tick for...
- `static RawValue(ref NativeCall call, int i) -> uint` — A `[Raw] uint` argument: the variable's value, or the raw value the program pushed.
- `static Ref<T>(ref NativeCall call, int i, uint type) -> T` — A live view of argument `i`'s variable as `T`.
- `static SetTime(ref NativeCall call, int i, TimeSpan value) -> void` — Writes a `TimeSpan` into a Time variable (ns = ticks * 100, saturated).
- `static Time(ref NativeCall call, int i) -> TimeSpan` — A Time variable (int64 nanoseconds) as a `TimeSpan` (ticks = ns / 100).

## ImpactNativeAttribute `0.2.4` — Makes a static method of a mod a synchronous Impact native "\<modid>.`ImpactNativeAttribute.Name`" (since 0.2.0-dev.29).
- `ImpactNativeAttribute(string name)`
- `Name { get; } -> string` — The native's name without the mod id.

## ImpactNativeEntryAttribute `0.2.4` — Generated code: the impact/natives.json entry of one [ImpactNative] method ("args" as JSON), which the SDK's KilnImpactNatives build task writes into the output's...
- `ImpactNativeEntryAttribute(string name, string args)`
- `Args { get; } -> string` — The entry's "args" array as JSON text.
- `Name { get; } -> string` — The native's name without the mod id.

## ImpactNativeEvent — A vanilla native ran inside a program (observe only; posted in the next Pre).
- `ArgBytes(int i) -> ReadOnlySpan<byte>` — The bytes of argument i's variable when it was larger than 4 bytes (else empty).
- `ArgCount { get; } -> int` — The number of arguments of the call.
- `ArgEntity(int i) -> EntityId` — Argument `i` as an entity; none when it is not connected.
- `ArgFloat(int i) -> float` — `ImpactNativeEvent.ArgU32` read as a float.
- `ArgU32(int i) -> uint` — The first 4 bytes of argument i's variable after the call (or the raw value).
- `Error { get; } -> byte` — The native's error byte: 0 = ok, 1 to 3 = the call suspended.
- `Impact { get; } -> ImpactRef` — The instance whose program called the native.
- `IsConnected(int i) -> bool` — True when argument `i` is a variable handle (0xFFFF0000|index), not 0 or a raw value.
- `Native { get; } -> uint` — The native's hash: FNV-1a-32 of its name.
- `NativeName { get; } -> string` — The native's name; its hash as `0x<hash>` when it is unknown.
- `RawArg(int i) -> uint` — The raw argument (a handle 0xFFFF0000|index, 0 = not connected, or a raw value).
- `Result { get; } -> byte` — The value the native pushed (applyDamage: 1 = the hit was not blocked).
- `Site { get; } -> uint` — The call-site id of the call in the program.
- `Step { get; } -> ulong` — The step the call ran in.

## ImpactNativeInfo — A native in the game's registry.
- `ImpactNativeInfo(uint Hash, string Name, int Argc, ImpactNativeKind Kind)`
- `Argc { get; init; } -> int` — The number of arguments.
- `Hash { get; init; } -> uint` — FNV-1a-32 of the native's name: what a program's call names.
- `Kind { get; init; } -> ImpactNativeKind` — Who registered it.
- `Name { get; init; } -> string` — The native's display name.

## ImpactNativeKind — Who registered a native in the game's registry (`ImpactNativeInfo.Kind`).
enum: Vanilla, Wrapped, Builtin, Managed, Sync `0.2.4`

## ImpactOptions — Options of `Abilities.RunImpact` / `Abilities.RunProgram`.
- `Components { get; init; } -> IReadOnlyList<SpawnComponent>?` — More spawn components (kiln.spawn's `SpawnOptions.Components`).
- `Configs { get; init; } -> ImpactConfigs?` — Config values for the instance (see `ImpactConfigs`).
- `Faction { get; init; } -> byte?` — The impact's faction (FactionType: Player 7, PlayerAlly 11, Vukah 3, ...).
- `Root { get; init; } -> EntityId` — The caster: the impact's ImpactHierarchy root and parent (kill credit, faction and same-root filters: the caster is...
- `Tag { get; init; } -> string?` — The tag kiln.spawn stores for the spawned entity (`SpawnOptions.Tag`).
- `Track { get; init; } -> bool` — Record the entity in kiln.spawn's per-world list (default: no; impacts are short-lived and never saved: they always...
- `YawDegrees { get; init; } -> float` — The spawned entity's yaw in degrees about the up axis.

## ImpactOrphanedEvent `0.2.56` — A tracked instance was seen orphaned for the first time (`Impacts.Track`): nothing names it any more and the game will never end it.
- `Instance { get; } -> ImpactInstanceInfo` — The instance when Kiln saw it orphaned.
- `Reason { get; } -> ImpactOrphanReason` — Why it is orphaned.
- `Step { get; } -> ulong` — The step Kiln saw it in.
- `Template { get; } -> Guid` — Its template (`Guid.Empty` when not known).

## ImpactOrphanReason `0.2.56` — Why an instance is orphaned (`ImpactInstanceInfo.Reason`).
enum: None, EntityGone, ImpactGone, Replaced

## ImpactPool `0.2.56` — One reading of the server world's impact pool (`Impacts.Pool`).
- `ImpactPool(long Live, long LivePeak, long UsedBytes, long PeakBytes, long CapacityBytes, int Tracks)`
- `CapacityBytes { get; init; } -> long` — The allocator's size in bytes (16 MiB per server world on every build seen; a client world has no pool).
- `Live { get; init; } -> long` — Live impact instances.
- `LivePeak { get; init; } -> long` — Their peak this world session.
- `PeakBytes { get; init; } -> long` — Their peak.
- `PeakPercent { get; } -> double` — The peak as a percentage of the capacity.
- `Tracks { get; init; } -> int` — Tracks live now (every mod's).
- `UsedBytes { get; init; } -> long` — Bytes of the impact allocator in use.
- `UsedPercent { get; } -> double` — Bytes in use as a percentage of the capacity (0 to 100).

## ImpactPoolPressureEvent `0.2.56` — The server world's impact memory reached a mod's threshold (`Impacts.WatchPressure`).
- `Pool { get; } -> ImpactPool` — The pool then.
- `Threshold { get; } -> double` — The threshold it reached, in percent.

## ImpactPressureWatch `0.2.56` — A mod's watch of the impact pool's usage (`Impacts.WatchPressure`).
- `Crossed -> Action<ImpactPoolPressureEvent>?` — The pool reached `ImpactPressureWatch.Percent` (also posted as `ImpactPoolPressureEvent`), in this mod's context.
- `Dispose() -> void` — Stops the watch.
- `Percent { get; } -> double` — The threshold, in percent of the pool's capacity.
- `RearmBelow { get; } -> double` — The usage it must fall below before the watch fires again (0: it fires once).

## ImpactProgramInfo — A program in the game's ImpactRegistry.
- `ImpactProgramInfo(uint Id, Guid Guid, int CodeWords, int ShutdownWords, int Variables, int DataBytes, int StackSize, int Streams, bool FromKiln)`
- `CodeWords { get; init; } -> int` — Words of code in the program.
- `DataBytes { get; init; } -> int` — Bytes of variable data one instance holds.
- `FromKiln { get; init; } -> bool` — True when Kiln inserted the program (a mod's), false for a game program.
- `Guid { get; init; } -> Guid` — The program's GUID.
- `Id { get; init; } -> uint` — The program's id: FNV-1a of its GUID's bytes (`Programs.IdOf`).
- `ShutdownWords { get; init; } -> int` — Words of shutdown code.
- `StackSize { get; init; } -> int` — The program's stack size.
- `Streams { get; init; } -> int` — The streams the program uses, as bits: OnCollision 1, OnHit 2, OnParry 4, EntityInRange 8.
- `Variables { get; init; } -> int` — The number of variables.

## ImpactRef — A running Impact program instance: the game's impact id, its program, the entity it runs on and that entity's ImpactHierarchy root (the caster of a player ability...
- `ImpactRef()`
- `ImpactRef(uint ImpactId, uint ProgramId, EntityId Self, EntityId Root)`
- `ImpactId { get; init; } -> uint` — The game's id of the instance.
- `ProgramId { get; init; } -> uint` — The id of the instance's program (FNV-1a of its GUID's bytes).
- `Root { get; init; } -> EntityId` — The entity's ImpactHierarchy root: the caster of a player ability; none when it has none.
- `Self { get; init; } -> EntityId` — The entity the program runs on.

## ImpactReleasedEvent `0.2.56` — Kiln put an instance on the game's end list for a mod: a track's clean-up (`ImpactReleasedEvent.Track` is that tracker) or a mod's `Impacts.Release`...
- `Instance { get; } -> ImpactInstanceInfo` — The instance when Kiln ended it.
- `Step { get; } -> ulong` — The step it was ended in.
- `Track { get; } -> ImpactTracker?` — The tracker whose clean-up ended it; null for a `Impacts.Release`.

## ImpactReleaseResult `0.2.56` — What `Impacts.Release` did.
enum: Released, AlreadyEnding, Owned, EntityAlive, NotSetUp, NotFound

## ImpactSignalEvent — A program called kiln.Signal(value, tag): Kiln's bridge from Impact programs to mods (fire and forget; posted in the next Pre).
- `AsEntity { get; } -> EntityId` — `ImpactSignalEvent.Value` as an entity id (its first 4 bytes).
- `AsFloat { get; } -> float` — `ImpactSignalEvent.Value` as a float (its first 4 bytes); 0 when it is shorter.
- `AsInt { get; } -> int` — `ImpactSignalEvent.Value` as an int: its first 4 bytes, or a 1-byte value as that byte; 0 otherwise.
- `Impact { get; } -> ImpactRef` — The instance whose program signalled.
- `Site { get; } -> uint` — The call-site id of the signal in the program.
- `Step { get; } -> ulong` — The step the program signalled in.
- `Tag { get; } -> uint` — The tag the program passed (the second argument of `kiln.Signal`).
- `Value { get; } -> byte[]` — The bytes of the value argument: a variable's bytes, or the raw 32-bit value.
- `ValueTypeHash { get; } -> uint` — The value variable's type hash (0 = a raw u32).

## ImpactSpawnEvent — spawnEntity ran (args: 0 the spawned entity (when connected), 5 template, 6 transform).
- `Position { get; } -> WorldPosition` — Position of the transform argument (32.32 fixed point in the engine).
- `Spawned { get; } -> EntityId` — The spawned entity (argument 0); none when it is not connected.
- `Template { get; } -> Guid` — The template's GUID (argument 5); empty when it is not connected.
- `TemplateName { get; } -> string?` — The template's name; null when there is no template or Kiln does not know it.

## ImpactStartedEvent — An Impact instance was created and the game copied its config values in (observe only; one step later).
- `Impact { get; } -> ImpactRef` — The instance that was created.
- `Instance { get; } -> ImpactInstance` — The live instance, to read or write its variables while it exists.
- `Step { get; } -> ulong` — The step the instance was created in.
- `TemplateName { get; } -> string?` — The entity's template name (looked up now; null when the entity is gone).
