# Blocks (Kiln.Blocks): core, part 1 of 2

## AbsorbBlock `0.2.56` — An absorb shield (temporary health) on a status: `Absorbs = new AbsorbBlock { Amount = 50, OnAbsorb = [Effects.Burn] }`, in JSON...
- `Amount { get; init; } -> int` — The health points it absorbs in all, 1 or more.
- `Color { get; init; } -> string?` — The colour of what is left of the pool on its holder's health bars (its own HUD bar and the over-head bars others...
- `OnAbsorb { get; init; } -> IReadOnlyList<EffectRef>?` — Runs on whoever dealt a hit the shield absorbed part of: a thorns, a hit back.
- `Types { get; init; } -> IReadOnlyList<DamageType>?` — The damage it absorbs: null, every type; else only the share of a hit of these types (the game's own split of the hit).

## AreaAffects — Whom an area, a cone, a beam, a zone or a chain reaches, judged from the caster by the game's own enemy and friend checks.
enum: Enemies, Friends

## AreaBlock — An area: who is in it is found when it happens.
- `Affects { get; init; } -> AreaAffects` — Whom the area reaches: enemies of the caster (the default) or its friends, as the game's own enemy and friend checks...
- `Effects { get; init; } -> IReadOnlyList<EffectRef>` — What each one in the area gets.
- `HitProps { get; init; } -> PropTargets` `1.0.0` — Whether breakable props in the area also take its damage: `PropTargets.None` (default, creatures only)...
- `Radius { get; init; } -> float` — Metres.
- `Vfx { get; init; } -> VfxRef?` — A VFX where the area is, once.

## BaseRulesBlock `0.2.17` — Base rules: room for more Flame Altars and larger build zones, without the game's names.
- `BuildAreaPercent { get; init; } -> int?` — Every altar level's build zone at this share of the game's own size (100 to 200 percent), at most 256 metres on an...
- `ExtraAltars { get; init; } -> int` — This many more Flame Altars than the game's own number at every Flame level (0 to 15); the result is at most 16.
- `const MaxAltars = 16 -> int` — The most Flame Altars a rule can ask for: the game counts no more than 16.
- `MinimumAltars { get; init; } -> int?` — At least this many Flame Altars at every Flame level (1 to 16); null leaves the game's numbers as the floor.
- `Sizes { get; init; } -> IReadOnlyList<AltarSize>?` — At least this full size for an altar of the given level (1 to 5), on each axis: finite, 0.5 to 256 metres, a...

## BlockApplicationChangedEvent `0.2.3` — A block of an external kind changed state for its mod: applied, refused, or gone.
- `After { get; } -> BlockApplyResult` — Where the plan stands now.
- `Before { get; } -> BlockApplyResult` — Where the plan stood before the change.
- `ModId { get; } -> string` — The id of the consumer mod: whose block it is.
- `Name { get; } -> string` — The block's name in that mod.

## BlockApplyResult `0.2.3` — A snapshot of where a plan stands.
- `ContentGeneration { get; init; } -> ulong` — The game's content generation the plan was applied (or last replayed) against.
- `GameName { get; init; } -> string` — The game's debug name of the primary block.
- `Generation { get; init; } -> ulong` — Counts applications in this process: the same for a plan applied again, 0 before it is applied, a new one when the...
- `Guid { get; init; } -> Guid` — The GUID, id and game name of the plan's primary block: known as soon as the plan is submitted.
- `Id { get; init; } -> uint` — The game's id of the primary block (FNV-1a of `BlockApplyResult.Guid`).
- `Ok { get; init; } -> bool` — True only when `BlockApplyResult.State` is `BlockApplyState.Applied`.
- `Reason { get; init; } -> string` — Why the plan is not applied: one word for the cause, then the detail (the causes are listed on `BlockApplyResult`).
- `RequestId { get; init; } -> ulong` — The compile this answers for.
- `State { get; init; } -> BlockApplyState` — Where the plan stands.

## BlockApplyState `0.2.3` — Where a block of an external kind stands for its consumer mod.
enum: PendingContent, Applied, Refused, Removed

## BlockClientsAttribute — What a block of this type asks of players' games, unless one of its fields asks for more.
- `BlockClientsAttribute(ClientsLevel level)`
- `Level { get; } -> ClientsLevel` — The level the block type asks of players' games.

## BlockCompileContext `0.2.3` — What a kind's compiler works with, for one block.
- `Effect(string key, EffectBlock block) -> BlockProduct` — An effect as a product of the plan: the primary, or one of up to 32 the primary names by...
- `GuidOf(string domain, string localName) -> Guid` — A stable GUID for something this block makes: the same for ever for this consumer mod, block name, `domain` and...
- `Item(string key, ItemBlock block) -> BlockProduct` — An item as a product of the plan.
- `KindId { get; } -> string` — The block's kind: `provider-mod:kind`.
- `ModId { get; } -> string` — The consumer mod: whose block this is.
- `Name { get; } -> string` — The block's name in the consumer mod.
- `Plan(string primaryKey, IReadOnlyList<BlockProduct> products) -> BlockPlan` — The plan: `primaryKey` names the one primary product; every other product is an effect.
- `PlanQuery(string primaryKey, IReadOnlyList<BlockProduct> products, LibraryCall<int, int> query, int request) -> BlockPlan` `0.2.64` — Freeze a typed authority query and an integer request alongside this plan's products.
- `ProductName(string key) -> string` — The name by which a block of this plan names another product of it (an effect, in a field that takes an effect by...
- `Resolve<T>(BlockRef<T> reference) -> ResolvedBlock<T>` — The identity of a block declared before this compile began: one of the consumer's (`name`) or another mod's...
- `Spell(string key, SpellBlock block) -> BlockProduct` — A spell as a product of the plan.
- `Status(string key, StatusBlock block) -> BlockProduct` — A status as a product of the plan.
- `Weapon(string key, WeaponBlock block) -> BlockProduct` — A weapon as a product of the plan.

## BlockError — A block is wrong: which block, which field and why.
- `BlockError(string block, string? field, string problem)`
- `Block { get; } -> string` — The name of the block that is wrong.
- `Field { get; } -> string?` — The field that is wrong, by its path in the block.
- `Problem { get; } -> string` — What is wrong with it, in words a mod author can act on.

## BlockHandle — What `Blocks.Define` gives back: a typed reference to the block and what it became.
- `GameName { get; } -> string` — The debug name it has in the game: what `Content.Items.Get`, `Items.Give` and data packs take.
- `Guid { get; } -> Guid` — The GUID of what it became in the game (an item, a buff).
- `Id { get; } -> uint` — The game's id of it (FNV-1a of the GUID).
- `LeftOut { get; } -> string?` `0.2.77` — Why Kiln left this block out: it needs a block that is broken, or cooked files that aren't there.
- `Mod { get; } -> string` — The mod that defined it.
- `Name { get; } -> string` — The block's name in that mod.

## `BlockHandle<T>`
- `Block { get; } -> T` — The block as defined.
- `PlacedTemplate { get; } -> Guid` `1.0.0` — The template of the thing the block places, for a prop, a station, a container, a door, a bed and a seat: what...

## BlockIds — Ids of what a block becomes.
- `static Derive(string mod, string kind, string name) -> Guid` — The derived GUID (game byte order = `Guid.ToByteArray`).
- `static Fnv(Guid g) -> uint` — FNV-1a-32 over a GUID's bytes: the game's id of an item, recipe or buff with that GUID.

## BlockKindDescriptor `0.2.3` — What a block kind is called and asks for.
- `Clients { get; init; } -> ClientsLevel` — The least this kind asks of players' games.
- `Format { get; init; } -> int` — The format of the kind's blocks.
- `Id { get; init; } -> string` — `provider-mod:kind`.
- `JsonSection { get; init; } -> string` — The section of blocks/*.json this kind reads: `provider-mod:plural`.
- `Requires { get; init; } -> IReadOnlyList<string>` — Capability names a plan of this kind needs when it is applied.
- `SchemaJson { get; init; } -> string` — JSON Schema (2020-12) of one block's payload, without `format`.

## BlockKindRegisteredEvent `0.2.3` — A kind was registered, or (`BlockKindRegisteredEvent.Removed`) taken away.
- `KindId { get; } -> string` — The kind that was registered or taken away: `provider-mod:kind`.
- `ProviderModId { get; } -> string` — The id of the mod that registered the kind.
- `Removed { get; } -> bool` — True when the kind was taken away, false when it was registered.

## BlockKindRegistration `0.2.3` — What `Blocks.RegisterKind` gives the provider: dispose it to take the kind away.
- `Dispose() -> void` — Takes the kind away.
- `Id { get; } -> string` — The kind's id: `provider-mod:kind`.

## BlockKindResult `0.2.3` — What `Blocks.RegisterKind` answers.
- `Ok { get; init; } -> bool` — True when the kind was registered.
- `Reason { get; init; } -> string` — Why it was not (`AlreadyRegistered`, `TooManyKinds`).
- `Registration { get; init; } -> BlockKindRegistration?` — The registration: dispose it to take the kind away.

## BlockPlan `0.2.3` — What one block of an external kind becomes: frozen.
- `ConsumerModId { get; } -> string` — The consumer mod: whose block this is.
- `InputHash { get; } -> string` — SHA-256 (hex) of the canonical record, descriptor, frozen products, selected primary and any query input.
- `KindId { get; } -> string` — The kind that compiled it: `provider-mod:kind`.
- `Name { get; } -> string` — The block's name in the consumer mod.
- `PrimaryKey { get; } -> string` — The `BlockProduct.Key` of the product that is the plan's primary block.
- `Products { get; } -> IReadOnlyList<BlockProduct>` — The products, in key order.
- `QueryId { get; } -> string?` `0.2.64` — The public operation named by this frozen plan, or null for a plan without behavior.

## BlockProduct `0.2.3` — One frozen built-in block of a plan.
- `CanonicalJson { get; } -> string` — The built-in block, as canonical JSON (the shape blocks/*.json takes, keys in ordinal order).
- `Key { get; } -> string` — The product's name inside its plan.
- `Kind { get; } -> BuiltInBlockProductKind` — Which built-in block it is.

## `BlockRef<T>` `0.2.3` — A reference a block kind's record makes to another block, by name: `name` (the consumer mod's) or `mod:name`.
- `BlockRef()`
- `BlockRef(string Value)`
- `Value { get; init; } -> string` — The name: the consumer mod's block `name`, or `mod:name` for another mod's.

## Blocks — Building blocks: say what you mean, Kiln makes the game's resources.
- `static Application(BlockHandle block) -> BlockApplyResult` `0.2.3` — Where a block of an external kind stands: the handle `Blocks.Define` gave for it.
- `static Application(BlockPlan plan) -> BlockApplyResult` `0.2.3` — Where a plan stands for the mod that compiled it.
- `static Apply(BlockPlan plan) -> BlockApplyResult` `0.2.3` — Applies a plan the calling mod compiled: Kiln lowers its frozen products with its own compilers and registers them...
- `static Available { get; } -> bool` — The services blocks compile to are there on this build.
- `static Compile<T>(string name, T block) -> BlockPlan` `0.2.3` — Compiles a block of an external kind as the calling mod's, and registers nothing: the provider's compiler runs once...
- `static Define(string name, AffixBlock block) -> AffixHandle` `0.2.2` — Defines an affix (a kind of rolled modifier on one item) as the calling mod's: the same registration as...
- `static Define(string name, AffixPoolBlock block) -> AffixPoolHandle` `0.2.2` — Defines an affix pool (which items roll which affixes) as the calling mod's: the same as `Affixes.DefinePool` and a...
- `static Define(string name, BuildingMaterialBlock block) -> TableBlockHandle<BuildingMaterialBlock>` — Defines a new building material as the calling mod's.
- `static Define(string name, BuildingMaterialPoolBlock block, DefinitionRegistrationOptions options) -> DefinitionRegistrationResult` `0.2.4` — Returns whether a pool is in the served boot table, durably accepted for the next start, or refused.
- `static Define(string name, CreatureVisualBlock block) -> CreatureVisualHandle` `0.2.58` — Defines one reusable visual template.
- `static Define(string name, DialogueBlock block) -> DialogueHandle` — Defines a dialogue as the calling mod's.
- `static Define(string name, GuideBlock block) -> GuideHandle` `1.0.0` — Defines a journal guide as the calling mod's: `Guides.Define` gets what it lowers to.
- `static Define(string name, LootTableBlock block) -> LootTableHandle` — Defines a loot table as the calling mod's.
- `static Define(string name, MaterialBlock block) -> MaterialBlockHandle` — Defines a material as the calling mod's.
- `static Define(string name, MaterialTweakBlock block) -> TableBlockHandle<MaterialTweakBlock>` — Changes a game material in place, as the calling mod's.
- `static Define(string name, QuestBlock block) -> QuestHandle` — Defines a quest as the calling mod's: `Quests.Define` gets what it lowers to.
- `static Define(string name, RarityRollBlock block) -> BlockHandle<RarityRollBlock>` `0.2.12` — Defines a rarity roll (which item types roll which rarity when they are crafted or dropped as loot) as the calling...
- `static Define(string name, RarityUpgradeBlock block) -> BlockHandle<RarityUpgradeBlock>` `0.2.12` — Defines a rarity upgrade (which items it takes, up to which rarity, and what each step costs) as the calling mod's...
- `static Define(string name, TerrainMaterialBlock block) -> TableBlockHandle<TerrainMaterialBlock>` — Defines a new terrain material as the calling mod's.
- `static Define(string name, VfxBlock block) -> VfxBlockHandle` — Defines a VFX as the calling mod's.
- `static Define(string name, VfxBlock block, DefinitionRegistrationOptions options) -> DefinitionRegistrationResult` `0.2.4` — Client: defines a VFX as the calling mod's and says what became of it: registered in this process, accepted for the...
- `static Define<T>(string name, T block) -> BlockHandle<T>` — Defines a block as the calling mod's.
- `static DumpPrograms(string directory) -> int` — Writes every program blocks made to `directory` (`<guid>.bin` + `.txt`, for `tools/impact/impact.py dis` and `lint`).
- `static Find(string name, string? mod = null) -> BlockHandle?` — A block a mod defined (its id, or null: the calling mod), or null.
- `static GetVfxRegistration(Guid registrationId) -> DefinitionRegistrationResult` `0.2.4` — Client: what became of a VFX definition since its `Blocks.Define` call, by its...
- `static ImportStat(ModValueKey key) -> UiStatImportRegistration` `0.2.17` — Declares that this mod's UI blocks show another mod's stat as `stats.<mod>/<id>` (since 0.2.0-dev.31; in a block...
- `static Lowered(string name, string? mod = null) -> string?` — What a block became, as JSON: the items, recipes, templates, buffs and programs, with the values given to them.
- `static MovesStatus(BlockHandle<WeaponBlock> weapon) -> MoveApplicationResult` `0.2.3` — Where a weapon's moves with follow-ups are: waiting for the game's data, applied, refused (and why), or removed with...
- `static Query(BlockHandle block, LibraryBinding<int, int> binding, LibraryWorld world) -> LibraryResult<int>` `0.2.64` — Ask the applied block's authority query with its frozen input.
- `static RegisterKind<T>(BlockKindDescriptor descriptor, IBlockKind<T> compiler) -> BlockKindResult` `0.2.3` — Registers a block kind as the calling mod's: a record of the mod's own (`T`) and the pure compiler that turns it...
- `static Report() -> IReadOnlyDictionary<string, (IReadOnlyList<string> Blocks, IReadOnlyList<string> Errors)>` — The mods with blocks, each with its block names and the errors of its data files.
- `static StatusOn(EntityId entity, BlockHandle status) -> StatusHold?` `0.2.56` — What Kiln keeps for `entity`'s `status` while it runs: what is left of its shield, whether a stun holds it (a HUD...
- `static UseGroundAim(string name) -> bool` `0.2.57` — Enables `ZoneBlock.GroundAim` for one spell or ability in the calling mod's `blocks/*.json` for this load.
- `static Warnings(string? mod = null) -> IReadOnlyList<string>` — What is not wrong but may not be what was meant: a block renamed without `Was`.

## BlockUi `0.2.17` — UI blocks at run time: a window's state (`WindowBlock.State`), a mod's own data for tables and trees (`Bindings`), the live game values windows show, and commands run...
- `static CommandStatus(string nonce, ulong requestId) -> Task<UiCommandResult>` — The state of a request `BlockUi.ExecuteOnServer` sent: from this game's receipt when its answer was final, else...
- `static DemandWorld(UiWorldFields fields) -> UiDemandRegistration` — Asks kiln-core to collect `fields` (any combination of `UiWorldFields`) until the registration is disposed or the...
- `static ExecuteOnServer(string literalCommand, CancellationToken cancellation = default(CancellationToken)) -> Task<UiCommandResult>` — Runs `literalCommand` on the server this game joined, as this game's player there (the server takes the player from...
- `static ReadWorld() -> UiWorldReadResult` — The newest publication of live game values: the local player's health, stamina and mana as the game has them (before...
- `static SetState(WindowRef window, string key, UiStateValue value, UiStateVersion? expected = null) -> Task<UiStateResult>` — Sets one state entry of one of this mod's windows.
- `static State(WindowRef window) -> UiStateReadResult` — The state of one of this mod's windows: its declared entries and its tab bars' and trees' own state, at one version.
- `const StateCapability = "ui.blocks.state" -> string` — The capability of window state and of these calls.

## BlockUi.Bindings `0.2.17` — A mod's own data for its UI blocks: define a source (a scalar, rows or a tree with typed fields) before the blocks that bind it as `mod.<id>`, on every side, then...
- `const Capability = "ui.blocks.bindings" -> string` — The capability of mods' own data.
- `static Current(string id) -> UiDataPublication?` `1.0.0` — The last committed publication of this mod's data source `id` (what windows show), in the terms `Bindings.Publish`...
- `static Define(string id, UiDataSchema schema) -> UiDataRegistration` — Declares a data source of this mod (at most 64).
- `static Defined { get; } -> IReadOnlyList<string>` `1.0.0` — The ids of this mod's data sources now (`Bindings.Define`d and not disposed), in ordinal order.
- `static Publish(string id, UiDataSnapshot snapshot) -> Task<UiDataPublishResult>` — Publishes a snapshot of a source: copied and checked at once, committed at Kiln's next service tick...
- `static Schema(string id) -> UiDataSchema?` `1.0.0` — The schema of this mod's data source `id`, as `Bindings.Define` took it; null when this mod has none of that id...

## `BootBlockId<T>` `0.2.3` — A staged definition's name: what other definitions and data files name it by (`BootBlockId.QualifiedName`).
- `BootBlockId(string Mod, string Kind, string Name)`
- `Kind { get; init; } -> string` — The kind (plural, as in blocks/*.json).
- `Mod { get; init; } -> string` — The defining mod.
- `Name { get; init; } -> string` — The block's name.
- `QualifiedName { get; } -> string` — `mod:name`, as a reference from another mod.

## `BootDefinitionResult<T>` `0.2.3` — What `BootDefinitions.Define` did.
- `BootDefinitionResult(bool Ok, string? Reason, BootBlockId<T>? Reference)`
- `Ok { get; init; } -> bool` — True when staged (the same definition again is fine).
- `Reason { get; init; } -> string?` — Why not: `DuplicateDefinition`, `PhaseClosed`, `TooMany`, `NotInBootKinds`; null when staged.
- `Reference { get; init; } -> BootBlockId<T>?` — The staged definition's name.

## BootDefinitions `0.2.3` — Stages a mod's block definitions in its `Mod.OnBoot`: `BootDefinitions.For(boot).Define("cold", new StatusBlock { ... })`.
- `Define<T>(string name, T definition) -> BootDefinitionResult<T>` — Stages `definition` as the mod's block `name`.
- `DefineJson(string kind, string name, string json) -> BootJsonDefinitionResult` — Stages one block given as JSON (the value of `blocks/*.json`'s `<kind>.<name>`, or for `"gameTree"` a...
- `static For(BootContext context) -> BootDefinitions` — The staging of `context`'s frame.

## BootDefinitionsCommittedEvent `0.2.3` — A mod's boot definitions are in the published generation: once per runtime activation of the mod (a hosted world's new instance gets it again, with the same...
- `BootDefinitionsCommittedEvent(string modId, ulong generation, IEnumerable<string> definitions)` — A new event.
- `Definitions { get; } -> IReadOnlyList<string>` — Its committed definitions, as `kind/key`.
- `Generation { get; } -> ulong` — The boot generation.
- `ModId { get; } -> string` — The mod.

## BootJsonDefinitionResult `0.2.3` — What `BootDefinitions.DefineJson` did.
- `BootJsonDefinitionResult(bool Ok, string? Reason, string Kind, string Key)`
- `Key { get; init; } -> string` — The block's name.
- `Kind { get; init; } -> string` — The kind.
- `Ok { get; init; } -> bool` — True when staged.
- `Reason { get; init; } -> string?` — Why not; null when staged.

## BuiltInBlockProductKind `0.2.3` — The built-in blocks a kind may make.
enum: Item, Weapon, Spell, Status, Effect

## CastAim `0.2.56` — How a spell is aimed (`CastBlock.Aim`).
enum: View, Ground

## CastAnimation — A cast animation with its timing.
- `CastAnimation(string Key, string Sequence, double ChargeSeconds)`
- `Animation { get; init; } -> MoveAnimation?` — The state the cast plays, as `MoveBlock.Animation` takes it: the full-body cast state when the motion has one, else...
- `static readonly Channel -> CastAnimation` `0.2.56` — The held channel (Shroud Beam's): what a `CastBlock.Channel` plays, and only it.
- `ChargeSeconds { get; init; } -> double` — The charge time the spell's tooltip shows, in seconds.
- `static readonly FastBolt -> CastAnimation` — The quick bolt from the staff (Ice Bolt's).
- `HitAt { get; init; } -> double?` — Seconds into the cast the spell leaves the staff, as `CastBlock.ReleaseAt` (give one of them, or the same number).
- `Key { get; init; } -> string` — The name JSON gives this animation (`"fast-bolt"`, `"lob"`).
- `static readonly Lob -> CastAnimation` — The longer lob (Fireball's).
- `Sequence { get; init; } -> string` — The game's own cast sequence it plays, by name.

## CastBlock — How a spell is cast.
- `Aim { get; init; } -> CastAim?` `0.2.56` — How the player aims it (a spell only).
- `AimRadius { get; init; } -> float?` `0.2.56` — With `CastBlock.Aim` = ground: the ring's radius in metres (more than 0, at most 50).
- `AimRange { get; init; } -> float?` `0.2.56` — With `CastBlock.Aim` = ground: how far the ring reaches, in metres (more than 0, at most 200; the game's cursor...
- `Animation { get; init; } -> CastAnimation?` — The motion.
- `Channel { get; init; } -> ChannelBlock?` `0.2.56` — Hold to cast: the spell plays the game's channel motion (`CastAnimation.Channel`), its delivery lasts for as long as...
- `Charges { get; init; } -> int?` — How many a cast takes of the spell's stack, or of an ability's item.
- `ChargeSeconds { get; init; } -> double?` `0.2.56` — A spell's charge time in seconds (its tooltip's Charge Time, the time the staff charges before it casts).
- `ManaCost { get; init; } -> int` — Mana one cast takes.
- `ReleaseAt { get; init; } -> double?` — Seconds into the animation the spell leaves the staff (cost, sound and effects move with it).
- `StaminaCost { get; init; } -> int` — Stamina one cast takes.
- `Vfx { get; init; } -> VfxRef?` — A VFX on the caster's hand, when the animation has its own: it takes that one's place and moment.

## ChannelBlock `0.2.56` — A held cast (`CastBlock.Channel`): the game's own channel, as its Shroud Beam's.
- `ManaPerSecond { get; init; } -> int` — Mana each second the cast is held, 0 or more.
- `ShroudFatigue { get; init; } -> bool?` `1.0.0` — Whether holding the cast brings Shroud Fatigue (the game takes Time in the Shroud from the caster).

## ClientsLevel — What a mod asks of players' games, lowest first: nothing, Kiln (definitions by the content sync), the mod itself (its own assets).
enum: None, Kiln, Mod

## ClientsModWhenAttribute — A field whose value can name the mod's own file or cue, which has to be on every player's game: a value that matches this regular expression asks for `ClientsLevel.Mod`.
- `ClientsModWhenAttribute(string pattern)`
- `Pattern { get; } -> string` — The regular expression a field's value is tested against: a value that matches asks for `ClientsLevel.Mod`.

## Damage — Shorthands for `DamageBlock`.
- `static Blunt(float n) -> DamageBlock` — A `DamageBlock` of `n` blunt damage.
- `static Cut(float n) -> DamageBlock` — A `DamageBlock` of `n` cutting damage.
- `static Fire(float n) -> DamageBlock` — A `DamageBlock` of `n` fire damage.
- `static Ice(float n) -> DamageBlock` — A `DamageBlock` of `n` ice damage.
- `static Lightning(float n) -> DamageBlock` — A `DamageBlock` of `n` lightning damage.
- `static Pierce(float n) -> DamageBlock` — A `DamageBlock` of `n` piercing damage.
- `static Poison(float n) -> DamageBlock` — A `DamageBlock` of `n` poison damage.
- `static Shroud(float n) -> DamageBlock` — A `DamageBlock` of `n` shroud damage.

## DamageBlock — Damage per kind.
- `Blunt { get; init; } -> float` — Blunt damage.
- `Boss { get; init; } -> MaxHealthPart?` `0.2.71` — What a boss takes instead: its own share and/or cap (what it leaves out is `DamageBlock.Elite`'s, else the ordinary...
- `Cut { get; init; } -> float` — Cutting damage.
- `Elite { get; init; } -> MaxHealthPart?` `0.2.71` — What an elite takes instead: its own `MaxHealthPart.MaxHealthShare` and/or `MaxHealthPart.MaxHealthCap` (what it...
- `Explosion { get; init; } -> int` — Explosion damage, the game's own `explosionDamage` in the hit's damage distribution.
- `Fire { get; init; } -> float` — Fire damage.
- `Flat { get; init; } -> bool` — On a spell: exactly this number, with no share of the staff's power.
- `Ice { get; init; } -> float` — Ice damage.
- `Lightning { get; init; } -> float` — Lightning damage.
- `MaxHealthCap { get; init; } -> float?` `0.2.71` — The most the `DamageBlock.MaxHealthShare` part of one hit deals, all its kinds together (several kinds keep their...
- `MaxHealthShare { get; init; } -> DamageShares?` `0.2.71` — More damage of these kinds as a share of the target's maximum health, found when the hit lands (each tick of a...
- `MaxHealthShareFor(EntityId target) -> DamageBlock` `0.2.71` — The damage `DamageBlock.MaxHealthShare` adds to the next hit on `target`, per kind: its maximum health (the game's...
- `MaxHealthShareFor(int maxHealth, CreatureRank? rank) -> DamageBlock` `0.2.71` — The damage `DamageBlock.MaxHealthShare` adds to one hit on a target with `maxHealth` maximum health that is `rank`...
- `Metal { get; init; } -> int` — Damage to metal, the game's own `metalDamage` in the hit's damage distribution.
- `static operator +(DamageBlock a, DamageBlock b) -> DamageBlock` — Adds two damages kind by kind.
- `Pierce { get; init; } -> float` — Piercing damage.
- `Poison { get; init; } -> float` — Poison damage.
- `Shroud { get; init; } -> float` — Shroud damage.
- `Stone { get; init; } -> int` — Damage to stone, the game's own `stoneDamage` in the hit's damage distribution: it hurts terrain, rocks and...
- `Total { get; } -> float` — The kinds that hurt, added up.
- `Wood { get; init; } -> int` — Damage to wood, the game's own `woodDamage` in the hit's damage distribution.

## DamageShares `0.2.71` — A share of the target's maximum health per damage kind (`DamageBlock.MaxHealthShare`): `{ "poison": 0.02 }` is 2%.
- `Blunt { get; init; } -> float` — Blunt damage.
- `Cut { get; init; } -> float` — Cutting damage.
- `Fire { get; init; } -> float` — Fire damage.
- `Ice { get; init; } -> float` — Ice damage.
- `Lightning { get; init; } -> float` — Lightning damage.
- `Pierce { get; init; } -> float` — Piercing damage.
- `Poison { get; init; } -> float` — Poison damage.
- `Shroud { get; init; } -> float` — Shroud damage.
- `Total { get; } -> float` — The shares added up.

## DigBlock `0.2.56` — A dig (`EffectBlock.Dig`): the ground at the effect's place is blasted out once, the way a bomb's crater is, by the game's own terraforming (its hardness rules, drops...
- `Along { get; init; } -> bool` — True: a bore into the surface: from the place on, along the line from the caster's chest through it, blasts at most...
- `Depth { get; init; } -> float` — With `DigBlock.Along`: how far past the place the bore reaches, in metres (0 to 32, default 4; at most 7...
- `Keep { get; init; } -> bool` — True (the default): the crater stays after a restart outside a base, as a player's digging does.
- `const MaxBlasts = 8 -> int` — The most blasts one `DigBlock.Along` dig makes (a mod starts 8 a server step).
- `const MaxNaturalRadius = 4 -> float` — The largest `DigBlock.Radius` with `DigBlock.Natural` (its per-cell provenance read).
- `Natural { get; init; } -> bool` — True: natural ground only, as the shipped world has it.
- `Radius { get; init; } -> float` — Metres, 0.25 to 8.
- `Sight { get; init; } -> LineOfSight?` — Null (the default, JSON `"off"`): no check.
- `Strength { get; init; } -> DigStrength` — How hard it digs.

## DigStrength `0.2.56` — How hard a `DigBlock` digs: the game's own blasts (`TerrainStrength`'s presets).
enum: Meteor, Soft, Tnt, TntT3, TntT4, Mine, Barrel

## EffectBlock — What happens.
- `AimRange { get; init; } -> float?` `0.2.56` — With `EffectBlock.At` = `PlaceAt.Aim` or `EffectBlock.Teleport` to the aim: how far the caster's view reaches, in...
- `Applies { get; init; } -> StatusApply?` — A status put on the target.
- `Area { get; init; } -> AreaBlock?` — Everything around the place the effect happens gets `AreaBlock.Effects`.
- `At { get; init; } -> PlaceAt` `0.2.56` — Where the effect's place is: where it happens (`PlaceAt.Here`, the default), or the point the caster aims at...
- `Casts { get; init; } -> AbilityRef?` — An ability the target casts, as if from code: its costs and cooldown apply, and a cast that is refused does nothing.
- `Chance { get; init; } -> double?` — 0..1: the whole effect happens this often.
- `Cleanses { get; init; } -> IReadOnlyList<BuffTag>?` `0.2.56` — Every debuff of these kinds taken off the target (`BuffTag`: `"poison"`, `"fire"`, `"frost"`, `"slow"`, `"bleed"`...
- `Damage { get; init; } -> DamageBlock?` — Damage to the target.
- `Dig { get; init; } -> DigBlock?` `0.2.56` — The ground at the effect's place is dug out, the way a bomb's crater is (the game's terraforming), owned by the...
- `Flinch { get; init; } -> Flinch` — How the target flinches.
- `Gives { get; init; } -> GiveBlock?` `0.2.56` — Items given to the target (with `EffectBlock.On` = caster, the caster)...
- `Heal { get; init; } -> int?` — Health given to the target.
- `Knockback { get; init; } -> Knockback` — How far the hit pushes the target.
- `Leech { get; init; } -> LeechBlock?` `0.2.56` — The caster gets back shares of the damage the hit that triggered this effect actually dealt (after armour, what the...
- `On { get; init; } -> EffectOn` — Who it is for: what the trigger gives it (what was hit, who has the status), or the caster, whoever wields the...
- `OnFail { get; init; } -> IReadOnlyList<EffectRef>?` `0.2.56` — Effects that run when this effect could not happen (since 0.2.0-dev.32.37): its `EffectBlock.Teleport` was refused...
- `Removes { get; init; } -> IReadOnlyList<StatusRef>?` — Statuses taken off the target: blocks of a mod, or `GameBuffs` constants.
- `Restores { get; init; } -> RestoreBlock?` — Mana, stamina and health given to the target.
- `Revives { get; init; } -> PlayerReviveBlock?` `0.2.71` — Revives the target when it is a downed player: the game's own revive outcome, as when a friend has finished holding...
- `Run { get; init; } -> NativeRef?` `0.2.4` — A mod's `[ImpactNative]` method, called first, in the effect's own program, the moment the effect happens...
- `Screen { get; init; } -> ScreenRef?` — A full-screen effect for the target, when it is a player, or for the players near the place.
- `Sound { get; init; } -> SoundRef?` — A sound at the target or the place, for everyone near it who has Kiln.
- `Spawns { get; init; } -> TemplateRef?` — Spawned at the target, or at the place: a `GameTemplates` constant or a template's GUID.
- `Teleport { get; init; } -> TeleportBlock?` `0.2.56` — The target (with `EffectBlock.On` = caster, the caster) is moved: to the caster's aim, or to the effect's place, by...
- `Then { get; init; } -> IReadOnlyList<EffectRef>?` — More effects, run after this one on the same target.
- `Vfx { get; init; } -> VfxRef?` — A VFX at the target or the place.

## EffectFailedEvent `0.2.56` — An effect of a mod's blocks did not happen (since 0.2.0-dev.32.37): a `TeleportBlock` or a sighted `DigBlock` was refused, or an effect at the caster's aim that has...
- `Blink { get; } -> BlinkResult?` — A teleport's checks and the game's teleport (`BlinkResult`); null for the rest.
- `Block { get; } -> string` — The block the effect is in, as "kind name" (`"spell blink"`).
- `Caster { get; } -> EntityId` — Who cast it (the effect's caster); `EntityId.None` when the server did not learn it.
- `Failure { get; } -> EffectFailure` — Why it did not happen.
- `Mod { get; } -> string` — The mod whose block it is.
- `Reason { get; } -> string` — Why, in words.
- `Target { get; } -> EntityId` — What it was for: the teleported target, or for a dig and an aim with no target, the caster.

## EffectFailure `0.2.56` — Why an effect did not happen (`EffectFailedEvent`, `EffectBlock.OnFail`).
enum: NoAim, Blocked, NoGround, OutOfBounds, NotKnown, NotMoved

## EffectOn — Who an `EffectBlock` is for.
enum: Target, Caster

## EffectRef — An effect: inline, from `Blocks.Define`, or by name.
- `static implicit operator EffectRef(BlockHandle<EffectBlock> handle) -> EffectRef` — The effect that `Blocks.Define` returned: the reference keeps the block and its `mod:name`.
- `static implicit operator EffectRef(EffectBlock block) -> EffectRef` — An effect written in place.
- `static implicit operator EffectRef(string name) -> EffectRef` — An effect by name: a block of this mod, or `"other-mod:name"` for another mod's.
- `Inline { get; } -> EffectBlock?` — The effect itself, when the reference was made from a block or a handle.
- `Name { get; } -> string?` — The effect's name: `mod:name` when made from a handle.

## EternalCast `0.2.56` — An eternal twin's cast numbers (`EternalSpell.Cast`), each its own or the spell's times a factor.
- `ChargeSeconds { get; init; } -> EternalValue?` — Its charge time in seconds (the tooltip's Charge Time).
- `ManaCost { get; init; } -> EternalValue?` — Mana one cast takes (whole, rounded).
- `StaminaCost { get; init; } -> EternalValue?` — Stamina one cast takes (whole, rounded).

## EternalDamage `0.2.56` — An eternal twin's damage (`EternalSpell.Damage`): one of `EternalDamage.Kinds`, `EternalDamage.Amount` and `EternalDamage.Mul`.
- `Amount { get; init; } -> double?` — The spell's main damage at this amount, in the same kinds and shares.
- `static implicit operator EternalDamage(DamageBlock kinds) -> EternalDamage` — Its own main damage.
- `static implicit operator EternalDamage(double amount) -> EternalDamage` — The spell's main damage at this amount.
- `Kinds { get; init; } -> DamageBlock?` — Its own main damage, kinds and amounts, at its own level (the staff's power adds to it as to the spell's).
- `Mul { get; init; } -> double?` — The spell's damage times this factor (more than 0): its main damage, and every other hit of its delivery, flat ones...
- `static Times(double factor) -> EternalDamage` — The spell's damage times `factor`: every hit of its delivery.

## EternalRecipe `0.2.56` — How an eternal twin is crafted (`EternalSpell.Recipe`): by default the game's rule for its eternals, 20 of the spell at the spell's recipe's station.
- `Comfort { get; init; } -> int?` — The comfort level it asks of whoever makes it.
- `Extra { get; init; } -> IDictionary<ItemRef, int>?` — More items on top of `EternalRecipe.Needs` (or of the default 20 of the spell): `{ ["Material_T4_Shroud_Liquid"] = 5 }`.
- `Makes { get; init; } -> int` — How many one craft gives.
- `Needs { get; init; } -> IDictionary<ItemRef, int>?` — Item and count, in place of the default (20 of the spell).
- `Seconds { get; init; } -> double?` — Seconds at a timed station.
- `Sheltered { get; init; } -> bool?` — A player crafts it only under a roof.
- `Station { get; init; } -> StationRef?` — Where it is crafted.

## EternalSpell `0.2.56` — The eternal twin of a `SpellBlock`: the game's eternal spells are never used up, have an item of their own (rolled attributes, rarity upgrades and perks stay with...
- `Bonus { get; init; } -> IDictionary<EquipBonus, double>?` — What having it selected adds, as `SpellBlock.Bonus`.
- `Cast { get; init; } -> EternalCast?` — Its cast's numbers: mana, charge time, stamina, each its own or the spell's times a factor.
- `Damage { get; init; } -> EternalDamage?` — Its damage: its own main damage (a `DamageBlock`, at its own level), the spell's main damage at another amount (a...
- `const DefaultStarter = "Ammo_T7_Spell_Fire_Ball_lvl45_Eternal" -> string` — The eternal a twin starts from when it names none: the Fireball's (a projectile spell with an item of its own).
- `Delivery { get; init; } -> IDictionary<string, EternalValue>?` — The numbers of its delivery, by the delivery's field name, each its own or the spell's times a factor: a zone's...
- `Description { get; init; } -> string?` — What it does, as players read it.
- `Level { get; init; } -> int?` — Its one item level.
- `Like { get; init; } -> string?` — The game's eternal spell it starts from, by item name or GUID (it brings the item of its own and the flags of an...
- `ManaCost { get; init; } -> int?` — Mana one cast takes.
- `Name { get; init; } -> string?` — Its name as players read it.
- `OnCast { get; init; } -> IReadOnlyList<EffectRef>?` — More effects on the caster as it leaves the staff, after the spell's `SpellBlock.OnCast`.
- `OnHit { get; init; } -> IReadOnlyList<EffectRef>?` — More effects on each one its delivery reaches, after the spell's: a projectile's `ProjectileBlock.OnHit`, or the...
- `OnImpact { get; init; } -> IReadOnlyList<EffectRef>?` — More effects where its projectile stops, after the spell's `ProjectileBlock.OnImpact`.
- `OnStart { get; init; } -> IReadOnlyList<EffectRef>?` — More effects at its zone's first hit, after the spell's `ZoneBlock.OnStart`.
- `Perks { get; init; } -> IReadOnlyList<PerkRef>?` — Its enhancements (5 at most): a game perk, a `PerkBlock` of this mod, `none`.
- `Rarity { get; init; } -> Rarity` — Its rarity.
- `Recipe { get; init; } -> EternalRecipe?` — How it is crafted.
- `const RecipeCount = 20 -> int` — How many of the spell the default recipe takes, as the game's eternal recipes do.
- `Texts { get; init; } -> IReadOnlyDictionary<string, ItemTexts>?` `0.2.71` — Texts per language, as the spell's (`SpellBlock.Texts`): `["fr"] = new ItemTexts { Name = "Rayon de givre eternel" }`.

## EternalValue `0.2.56` — A number an eternal twin changes (`EternalSpell.Cast`, `EternalSpell.Delivery`): its own value (a number, in C# and JSON), or the spell's times a factor...
- `static implicit operator EternalValue(double value) -> EternalValue` — A value of its own.
- `Mul { get; init; } -> double?` — The spell's value times this factor (more than 0).
- `static Times(double factor) -> EternalValue` — The spell's value times `factor`.
- `Value { get; init; } -> double?` — Its own value.

## Flinch — How hard a hit makes its target flinch: the game's hit reaction, by its number.
enum: None, VeryLight, Light, Medium, Heavy, Boss `0.2.56`, LongStun `0.2.56`, TrapStun `0.2.56`, ThrowIntoAir `0.2.56`

## GameDelivery `0.2.56` — A spell's delivery that is the game's own: the projectile, beam or meteor of the game spell the spell is `SpellBlock.Like`, with its own hit (its damage kinds from...
- `static readonly Keep -> GameDelivery` — The one value: keep the game spell's delivery.

## GameTreeBlock `1.0.0` — Game-tree definitions (`nodes`, `edits`, `labels`) staged in `Mod.OnBoot` in the same format as `skills/*.json`'s `"gameTree"` section.
- `Comment { get; init; } -> string?` — Optional human note ignored by Kiln.
- `Edits { get; init; } -> IReadOnlyList<Json.Nodes.JsonObject>?` — In-place edits of existing game nodes (same shape as `skills/*.json gameTree.edits`).
- `static From(IEnumerable<GameNodeDefinition>? nodes = null, IEnumerable<GameNodeEdit>? edits = null, IEnumerable<GameTreeLabelEdit>? labels = null) -> GameTreeBlock` — Builds a `GameTreeBlock` from typed `GameNodeDefinition`, `GameNodeEdit` and `GameTreeLabelEdit` values.
- `static FromJson(string json) -> GameTreeBlock` — Parses a `skills/*.json "gameTree"` JSON object (or a full `skills/*.json` document containing `"gameTree"`) into a...
- `Labels { get; init; } -> IReadOnlyList<Json.Nodes.JsonObject>?` — SKILLS page spec label edits and additions (same shape as `skills/*.json gameTree.labels`).
- `Nodes { get; init; } -> IReadOnlyList<Json.Nodes.JsonObject>?` — Game-tree node definitions (same shape as `skills/*.json gameTree.nodes`).

## GiveBlock `0.2.56` — Items an effect gives (`EffectBlock.Gives`): to the target, or with `EffectBlock.On` = caster to the caster.
- `Count { get; init; } -> int` — How many, 1 to 65535.
- `Item { get; init; } -> string` — The item: an item block of this mod by name, `"other-mod:name"`, or one of the game's items by its name...

## HitsDealtBlock `0.2.56` — A status's trigger on the hits its holder deals (`StatusBlock.OnHitDealt`): "the next 3 melee hits set the target on fire".
- `Attacks { get; init; } -> AttackCategories` — Only hits of these kinds count: `AttackCategories.Melee`, `Melee | Magic`; in JSON `"melee"` or `"melee, magic"`.
- `Consume { get; init; } -> bool` — True: the status ends with its last hit (the game's buffs have no stacks: it goes whole).
- `CountKilnHits { get; init; } -> bool` — True: Kiln's own hits count too (`Combat.Damage` hits, and the hits of building-block triggered effects, statuses...
- `Effects { get; init; } -> IReadOnlyList<EffectRef>` — What happens to what was hit.
- `Hits { get; init; } -> int?` — How many hits each application gives (at least 1).
- `Targets { get; init; } -> TriggerTargets` `1.0.0` — Which targets count: everything (`TriggerTargets.All`, the default), creatures and players only...

## IBlock — Something `Blocks.Define` takes: a spell, a weapon, a status, an effect.

## `IBlockKind<T>` `0.2.3` — A block kind's compiler.
- `Compile(BlockCompileContext context, T block) -> BlockPlan` — What `block` becomes.

## `IBlockRef<T>` — A reference to a block of type `T`: the block written in place, a handle, or a name (in JSON, a string).
- `Inline { get; } -> T?` — The block itself, when the reference holds one.
- `Make(T? inline, string? name) -> IBlockRef<T>` — Makes a reference from what was read: an inline block, or a name.
- `Name { get; } -> string?` — The block's name, when the reference has one.

## IDeliveryBlock — How a spell, an attack or an ability reaches what it affects: `ProjectileBlock`, `SelfBlock`, `AroundBlock`, `ConeBlock`, `BeamBlock`, `ZoneBlock`, `ChainBlock`...

## IPremade — Premade instances that JSON names by `IPremade.Key`.
- `Key { get; } -> string` — The name JSON uses for this premade.

## ItemRef — An item a recipe needs: a `GameItems` constant, or an item this mod defines (a handle or its block name).
- `ItemRef()`
- `ItemRef(string Value)`
- `static implicit operator ItemRef(BlockHandle handle) -> ItemRef` — The item that `Blocks.Define` returned, as the game's debug name (`BlockHandle.GameName`).
- `static implicit operator ItemRef(string value) -> ItemRef` — An item by name: a `GameItems` constant, or the block name of an item this mod defines.
- `Value { get; init; } -> string` — The item as written: a `GameItems` constant, an item of this mod by its block name, or (made from a handle) the...

## ITweakable — A block that lets its author go below it: game fields it does not cover, set on what it made.
- `Tweak { get; } -> FieldValues` — The game fields to set on what the block made.

## Knockback — How far a hit pushes its target: the game's push-back strength, by its number.
enum: None, Small, Normal, Big, VeryBig, VerySmall, PullSmall, PullNormal

## LeechBlock `0.2.56` — Shares of the damage a hit actually dealt (what the target lost, after armour) that the caster gets back (`EffectBlock.Leech`): 0.25 is a quarter.
- `Health { get; init; } -> float` — Share given back as health.
- `Mana { get; init; } -> float` — Share given back as mana.
- `Stamina { get; init; } -> float` — Share given back as stamina.

## MaxHealthPart `0.2.71` — An elite's or a boss's own share of maximum health and cap (`DamageBlock.Elite`, `DamageBlock.Boss`)...
- `MaxHealthCap { get; init; } -> float?` — The cap, instead of the next one down's.
- `MaxHealthShare { get; init; } -> DamageShares?` — The share of the target's maximum health per kind, instead of the next one down's.

## NpcCombat `0.2.63` — A combat body for one `NpcBlock` clone.
- `Brain { get; init; } -> string` — The tuning premade his enemy brain comes from (`AIs`): `"companion"` (the default: the game's own player-ally...
- `Styles { get; init; } -> IReadOnlyList<VillagerFightStyle>` — The move sets his graph gets (kiln.playeranim's villager merge); a fight order picks one of them.

## PlaceAt `0.2.56` — Where an effect's place, a zone or a summon is (`EffectBlock.At`, `ZoneBlock.At`, `SummonBlock.At`).
enum: Here, Aim

## PlayerReviveBlock `0.2.71` — A revive of a downed player (`EffectBlock.Revives`, since 0.2.0-dev.33.23).
- `DisplayName { get; } -> string` — In words, never null or empty: "Revive at 50% health".
- `Health { get; init; } -> double` — The share of the player's maximum health they get back: above 0, at most 1 (0.5 = half; to a thousandth).
