# Api (Kiln.Api): part 3 of 4

## GameAttributes.Guids `0.2.56` — The attribute GUIDs as text, the form game data and blocks reference an attribute by.
- 307 `const string` members, one for each `GameAttributes` member of the same name (`GameAttributes.Guids.AllyAggroMultiplier`)

## GameAttributes.Ids `0.2.56` — The attribute ids as numbers (constants: for `switch` cases and attribute arguments).
- 307 `const uint` members, one for each `GameAttributes` member of the same name (`GameAttributes.Ids.AllyAggroMultiplier`)

## GameEvents — The game's ECS events of one step, and posting events into its queue (kiln.types).
- `static Each(GameType type, Action<ReflectedValue> handler) -> int` `0.2.13` — `GameEvents.Each` for a type resolved once (`GameTypes.Find`, `GameTypes.Events`): no name lookup at all.
- `static Each(string type, Action<ReflectedValue> handler) -> int` — Every event of `type` the server world produced in the step that just ended (call it in `Context.Tick.Post`).
- `static Post(GameType type, IReadOnlyDictionary<string, object?> fields) -> bool` `0.2.13` — `GameEvents.Post` for a type resolved once.
- `static Post(string type, IReadOnlyDictionary<string, object?> fields) -> bool` — Posts an event with the named fields set (checked; unnamed fields, including timeStamp, are 0).

## GameField — A field of a reflected struct.
- `GameField()`
- `GameField(string Name, GameType Type, int Offset)`
- `Name { get; init; } -> string` — The field's name.
- `Offset { get; init; } -> int` — Where the field starts, in bytes, in the struct that declares it.
- `Type { get; init; } -> GameType` — The field's type.

## GameLogEvents — Lines of the game's own log.
- `Line -> Action<LogLevel, string>?` — One game log line (without trailing newline), on the tick thread, a step or so after it was written.

## GameModelRef `0.2.61` — A typed reference to a game model (since 0.2.0-dev.33.3).
- `DisplayName { get; } -> string` — A name to show for the model, never null or empty: the item's name, a readable name made from the template name, the...
- `Equals(GameModelRef other) -> bool`
- `IsNone { get; } -> bool` — True for `GameModelRef.None`.
- `IsPortable { get; } -> bool` — True for an item, prop or model reference: safe to store, serialize and send to another player.
- `static Item(ItemId item) -> GameModelRef` — The icon model of `item`.
- `ItemId { get; } -> ItemId` — The item of an `GameModelRefKind.Item` reference; `ItemId.None` otherwise.
- `Key { get; } -> string` — The stable text form of a portable reference: `item:0x<8 hex digits>`, `prop:<template name>` or `model:<GUID>`.
- `Kind { get; } -> GameModelRefKind` — What this reference names.
- `const MaxPropKeyBytes = 127 -> int` — The longest prop key in UTF-8 bytes (the native record keeps 127 and a terminator).
- `static Model(Guid model) -> GameModelRef` `0.2.74` — The model with this GUID (a `keen::RenderModel`: one of the game's, or a mod's cooked model).
- `ModelId { get; } -> Guid` `0.2.74` — The model's GUID of a `GameModelRefKind.Model` reference; `Guid.Empty` otherwise.
- `static None { get; } -> GameModelRef` — No model.
- `static operator !=(GameModelRef a, GameModelRef b) -> bool` — Inequality.
- `static operator ==(GameModelRef a, GameModelRef b) -> bool` — Equality (`GameModelRef.Equals`).
- `static Prop(string propKey) -> GameModelRef` — The model of the template named `propKey` (exact, case-sensitive), for example `Prop_Lantern_01`.
- `PropKey { get; } -> string?` — The template name of a `GameModelRefKind.Prop` reference; null otherwise.
- `static TryParse(string? text, out GameModelRef value) -> bool` — Reads the text form `GameModelRef.Key` gives for a portable reference (`item:0x1234abcd`, `item:305441741`...

## GameModelRefKind `0.2.61` — What a `GameModelRef` names.
enum: None, Item, Prop, LiveVisual, Model `0.2.74`

## GameModelRefKinds `0.2.61` — Display names of `GameModelRefKind` values.
- `static DisplayName(GameModelRefKind kind) -> string` — A readable name of `kind`, never null or empty.

## GamePixelFormat `0.2.13` — The game's pixel formats (`keen::PixelFormat`), with the game's numbers: the value a texture resource stores is the enum value.
enum: None, R4G4UnormPack8, R4G4B4A4UnormPack16, B4G4R4A4UnormPack16, R5G6B5UnormPack16, B5G6R5UnormPack16, R5G5B5A1UnormPack16, B5G5R5A1UnormPack16, A1R5G5B5UnormPack16, R8Unorm, R8Snorm, R8Uscaled, R8Sscaled, R8Uint, R8Sint, R8Srgb, R8G8Unorm, R8G8Snorm, R8G8Uscaled, R8G8Sscaled, R8G8Uint, R8G8Sint, R8G8Srgb, R8G8B8Unorm, R8G8B8Snorm, R8G8B8Uscaled, R8G8B8Sscaled, R8G8B8Uint, R8G8B8Sint, R8G8B8Srgb, B8G8R8Unorm, B8G8R8Snorm, B8G8R8Uscaled, B8G8R8Sscaled, B8G8R8Uint, B8G8R8Sint, B8G8R8Srgb, R8G8B8A8Unorm, R8G8B8A8Snorm, R8G8B8A8Uscaled, R8G8B8A8Sscaled, R8G8B8A8Uint, R8G8B8A8Sint, R8G8B8A8Srgb, B8G8R8A8Unorm, B8G8R8A8Snorm, B8G8R8A8Uscaled, B8G8R8A8Sscaled, B8G8R8A8Uint, B8G8R8A8Sint, B8G8R8A8Srgb, A8B8G8R8UnormPack32, A8B8G8R8SnormPack32, A8B8G8R8UscaledPack32, A8B8G8R8SscaledPack32, A8B8G8R8UintPack32, A8B8G8R8SintPack32, A8B8G8R8SrgbPack32, A2R10G10B10UnormPack32, A2R10G10B10SnormPack32, A2R10G10B10UscaledPack32, A2R10G10B10SscaledPack32, A2R10G10B10UintPack32, A2R10G10B10SintPack32, A2B10G10R10UnormPack32, A2B10G10R10SnormPack32, A2B10G10R10UscaledPack32, A2B10G10R10SscaledPack32, A2B10G10R10UintPack32, A2B10G10R10SintPack32, R16Unorm, R16Snorm, R16Uscaled, R16Sscaled, R16Uint, R16Sint, R16Sfloat, R16G16Unorm, R16G16Snorm, R16G16Uscaled, R16G16Sscaled, R16G16Uint, R16G16Sint, R16G16Sfloat, R16G16B16Unorm, R16G16B16Snorm, R16G16B16Uscaled, R16G16B16Sscaled, R16G16B16Uint, R16G16B16Sint, R16G16B16Sfloat, R16G16B16A16Unorm, R16G16B16A16Snorm, R16G16B16A16Uscaled, R16G16B16A16Sscaled, R16G16B16A16Uint, R16G16B16A16Sint, R16G16B16A16Sfloat, R32Uint, R32Sint, R32Sfloat, R32G32Uint, R32G32Sint, R32G32Sfloat, R32G32B32Uint, R32G32B32Sint, R32G32B32Sfloat, R32G32B32A32Uint, R32G32B32A32Sint, R32G32B32A32Sfloat, R64Uint, R64Sint, R64Sfloat, R64G64Uint, R64G64Sint, R64G64Sfloat, R64G64B64Uint, R64G64B64Sint, R64G64B64Sfloat, R64G64B64A64Uint, R64G64B64A64Sint, R64G64B64A64Sfloat, B10G11R11UfloatPack32, E5B9G9R9UfloatPack32, D16Unorm, X8D24UnormPack32, D32Sfloat, S8Uint, D16UnormS8Uint, D24UnormS8Uint, D32SfloatS8Uint, BC1RgbUnormBlock, BC1RgbSrgbBlock, BC1RgbaUnormBlock, BC1RgbaSrgbBlock, BC2UnormBlock, BC2SrgbBlock, BC3UnormBlock, BC3SrgbBlock, BC4UnormBlock, BC4SnormBlock, BC5UnormBlock, BC5SnormBlock, BC6HUfloatBlock, BC6HSfloatBlock, BC7UnormBlock, BC7SrgbBlock

## GameSystem — One of the game's ECS systems, with its profiler numbers.
- `GameSystem(int Index, string Name, ulong Rva, bool Enabled, ulong Calls, double Milliseconds, string World)`
- `Calls { get; init; } -> ulong` — How many times it ran since the profiler started.
- `Enabled { get; init; } -> bool` — False while the system is switched off (the game skips it).
- `Index { get; init; } -> int` — The system's position in the list, which is sorted by name.
- `Milliseconds { get; init; } -> double` — Elapsed slice time including waits, summed across threads since profiling started.
- `Name { get; init; } -> string` — The system's name (`stamina_depletion_sprint`).
- `Rva { get; init; } -> ulong` — Where the system's update function is, relative to the image base.
- `World { get; init; } -> string` — Where it ran while profiling: `"server"`, `"client"` or `"both"`; empty when it has no calls.

## GameSystems — The game's ECS systems (the code it runs every step: stamina drain, durability loss, fall damage, spawners...) and their profiling data (kiln.types).
- `static All { get; } -> IReadOnlyList<GameSystem>` — Every system, sorted by name.
- `static Available { get; } -> bool` — Whether switching and profiling work on this build.
- `static Find(string name) -> GameSystem?` — The system with this name; null when there is none, or kiln.types is not running.
- `static Hook(string name, Action? before = null, Action? after = null) -> IDisposable` — Runs callbacks immediately before and after a game's system update, once per slice.
- `static Profile(bool on) -> void` — On: starts the profiler from zero.
- `static ProfileSeconds { get; } -> double` — How long the profiler has run (or ran), seconds.
- `static Profiling { get; } -> bool` — True while the profiler runs.
- `static Search(string words) -> IEnumerable<GameSystem>` — Systems whose name holds every word: `Search("fall damage")` finds fall_damage_infliction.
- `static SetEnabled(string name, bool enabled) -> void` — Claims or releases this caller's disabling switch.
- `static Stats() -> IReadOnlyList<GameSystem>` — The systems that ran while profiling, costliest first.
- `static TurnAllOn() -> int` — Releases this caller's switches.

## GameTexture `0.2.13` — Game texture pixels in code: decodes the bytes of a game texture (any `GamePixelFormat` kiln mode's `image.decode_texture` reads) to RGBA8 pixels, and encodes RGBA8...
- `static ByteSize(GamePixelFormat format, int width, int height) -> int` — The bytes of one image of `width` x `height` in `format` (block formats: whole 4x4 blocks).
- `static Decode(ReadOnlySpan<byte> data, GamePixelFormat format, int width, int height) -> byte[]` — Decodes one image of `width` x `height` pixels in `format` to RGBA8 (`width * height * 4` bytes).
- `static DecodeMip(ReadOnlySpan<byte> mipChain, GamePixelFormat format, int width, int height, int mip) -> byte[]` — Decodes level `mip` of a mip chain: the levels one after another, largest first, as a game texture's data holds them.
- `static Encode(ReadOnlySpan<byte> rgba, int width, int height, GamePixelFormat format) -> byte[]` — Encodes RGBA8 pixels (`width * height * 4` bytes) to `format`.
- `static MipOffset(GamePixelFormat format, int width, int height, int mip) -> int` — Where level `mip` of a mip chain starts: the sum of `GameTexture.ByteSize` of the larger levels.

## GameTreeContext `1.0.0` — Context for `Mod.OnGameTree`: runs once per process right after the game's base `SkillTreeResource` (including any changes from ShroudForge, EML, or other loaders) is...
- `ModId { get; } -> string` — The mod's id.
- `Open { get; } -> bool` — True while `Mod.OnGameTree` is running; false once it has returned.
- `Side { get; } -> ModSide` — The side this process runs as (server or client).

## GameType — One of the game's reflected types (about 11,000 on the server, 12,600 in the game).
- `Alignment { get; } -> int` — The type's alignment in bytes.
- `AllFields { get; } -> IEnumerable<GameField>` — Every field, base classes first.
- `ArrayLength { get; } -> int` — A static array's element count (0 for other kinds).
- `Base { get; } -> GameType?` — A struct's base class, or null.
- `Defaults { get; } -> byte[]?` — The game's default value (`GameType.Size` bytes), or null when the type has none.
- `EnumValues { get; } -> IReadOnlyList<(string Name, long Value)>` — An enum's or bitmask's values (name, value).
- `Field(string name) -> GameField?` — A field by name, base classes included (a derived class's field hides a base class's of the same name).
- `FieldCount { get; } -> int` — Own fields (struct) or values (enum, bitmask).
- `Fields { get; } -> IReadOnlyList<GameField>` — Own fields, in the game's order.
- `Flags { get; } -> byte` — The game's flags byte for the type.
- `Hash { get; } -> uint` — FNV-1a-32 of `GameType.QualifiedName`: the key of the game's component and event lookups.
- `ImpactName { get; } -> string?` `0.2.3` — The name Impact scripts use for this type: `"ecs.Health"` for `keen::ecs::Health`, `"float32"` for `keen::float32`...
- `Index { get; } -> int` — The type's position in the game's type table.
- `Inner { get; } -> GameType?` — A struct's base class; an array's, optional's or typedef's element or target; else null.
- `Kind { get; } -> GameTypeKind` — The game's primitive kind of the type.
- `Name { get; } -> string` — "Health".
- `QualifiedName { get; } -> string` — "keen::ecs::Health".
- `Resolved { get; } -> GameType` — The type a typedef names (followed to the end), else this type.
- `Size { get; } -> int` — The type's size in bytes.

## GameTypeKind — The game's primitive kinds (kiln_types.h KILN_TYPE_*).
enum: None, Bool, U8, S8, U16, S16, U32, S32, U64, S64, F32, F64, Enum, Bitmask8, Bitmask16, Bitmask32, Bitmask64, Typedef, Struct, StaticArray, DsArray, DsString, DsOptional, DsVariant, BlobArray, BlobString, BlobOptional, BlobVariant, ObjectReference, Guid

## GameTypes — The game's reflected types: every name, size, field, base class, enum value and default value of the running build, read from the game itself (kiln.types).
- `static All { get; } -> IEnumerable<GameType>` — Every type, in the game's order (read-only, built once per type table).
- `static Available { get; } -> bool` — Whether the type table was found on this build.
- `static ByHash(uint hash) -> GameType?` — The type whose `GameType.Hash` is `hash`; null when there is none or kiln.types is not running.
- `static ByImpactName(string impactName) -> GameType?` `0.2.3` — The one type whose `GameType.ImpactName` is `impactName` exactly (ordinal, case-sensitive; a short or qualified name...
- `static Components { get; } -> IReadOnlyList<GameType>` — The game's ECS component types (read-only, built once per type table).
- `static Count { get; } -> int` — The number of types in the table; 0 when kiln.types is not running.
- `static Events { get; } -> IReadOnlyList<GameType>` — The game's ECS event types (read-only, built once per type table).
- `static Find(string name) -> GameType?` — By name: "keen::ecs::Health" exactly, or a short name ("Health", "ItemInfo") that is unique.
- `static FindAllByImpactName(string impactName) -> IReadOnlyList<GameType>` `0.2.3` — Every type whose `GameType.ImpactName` is `impactName` exactly (ordinal), in the game's order; empty when none.
- `static Search(string words) -> IEnumerable<GameType>` — Types whose qualified name holds every word (any order, any case): `Search("player input")`.
- `static Status { get; } -> string` — What kiln.types found, in words ("" when everything works).
- `static TypeOf(object? value) -> GameType?` — The reflected type of a value (EML's `types.of`): a `ReflectedValue` (a component or an event copy), a...

## GameValueCodec — Reads and writes one scalar value with the game's layout and Kiln's checks.
- `static Fits(long v, GameTypeKind kind, int size) -> bool` — Whether `v` fits a field of that kind and size.
- `static Format(object value, GameTypeKind kind, IReadOnlyList<(string Name, long Value)>? enumValues = null) -> string` — A value as text: numbers, bools, bitmasks in hex, enums as `Name (n)`.
- `static IsScalar(GameTypeKind k) -> bool` — True for kinds stored as plain numbers (bool, integers, floats, enums, bitmasks).
- `static Read(ReadOnlySpan<byte> data, GameTypeKind kind, int size) -> object` — The value at `data`: bool, long (integers, enums, bitmasks), ulong (u64) or double (floats).
- `static Read(ReadOnlySpan<byte> data, GameTypeKind kind, int size, IReadOnlyList<(string Name, long Value)>? enumValues) -> object` — Reads a scalar, preserving declared enum values when their stored bits represent a negative value.
- `static Write(Span<byte> data, GameTypeKind kind, int size, object? value, IReadOnlyList<(string Name, long Value)>? enumValues = null, string field = "value") -> void` — Checks `value` against the field and writes it.

## IEntityEvent `0.2.2` — An event about entities (a hit's target and attacker, a death's victim).
- `Involves(EntityId entity) -> bool` — Whether the event is about `entity`: any entity it names as taking part (for a hit: the target, the part hit, the...

## `IGameAttribute<TSelf, TValue>` `0.2.2` — A generated ECS component that is a game attribute (its base chain runs through `keen::ecs::AttributeComponent`: `Health`, `Stamina`, `Fuel`, ...).
- `ValuesOf(ref TSelf self) -> Span<TValue>` — The value slots of `self`, over its own memory.

## `IGameComponent<TSelf>` `0.2.2` — A generated struct that is an ECS component of the game (the dump's component list).

## `IGameEvent<TSelf>` `0.2.2` — A generated struct that is an ECS event of the game (the dump's event list).

## `IGameStruct<TSelf>` `0.2.2` — A struct generated from the game's reflection table (every nested type of `Kiln.Ecs` that is a struct).
- `Hash { get; } -> uint` — The engine's type hash: FNV-1a-32 of `IGameStruct.QualifiedName`.
- `Layout { get; } -> ulong` — The layout hash: FNV-1a-64 over the type's canonical layout text, which covers every type inside it...
- `Name { get; } -> string` — The game's short name (for an ECS component, the name kiln.world uses).
- `QualifiedName { get; } -> string` — The game's qualified name, such as `keen::ecs::Health`.
- `Size { get; } -> int` — The size in bytes, the engine's and the C# struct's.

## IKilnResult — The shape of a result by Kiln's error rule: `IKilnResult.Ok` false with a `IKilnResult.Reason` when the game refused.
- `Ok { get; } -> bool` — True when the action happened.
- `Reason { get; } -> string?` — Why it did not happen; null when `IKilnResult.Ok`.

## ImcMessage — One inter-mod message.
- `Method { get; } -> string` — What the sender asks for; the receiver decides what the names mean.
- `Payload { get; } -> object?` — The data that goes with it; null when there is none.
- `PayloadAs<T>() -> T?` — The payload as `T`, or default when it is something else.
- `Sender { get; } -> string` — The sending mod's id (`kiln` when Kiln or a service sent it).

## IReadOnlyGameData `0.2.3` — The game's data before the game is entered: a bounded offline view, never the live registries.
- `Read(string key) -> BootDataResult` — One record: `item:<debugName>`, `template:<debugName>`, `skill:0x<8 hex digits>`...

## IResultEvent — An event with an `EventResult`; see `ResultEvent`.
- `Result { get; set; } -> EventResult` — The decision so far; `EventResult.Default` until a handler sets one.

## ItemIconAttribute `1.0.0` — Kiln's settings form shows this option of an enum config entry as a game item in an item slot (the game's icon, tinted by the item's rarity when Kiln knows it).
- `ItemIconAttribute(string item)`
- `Item { get; } -> string` — The item as given: a debug name or an id.

## ItemId — An item type: FNV-1a-32 of the item's 16 GUID bytes, as the game computes it (and the dashboard catalog uses).
- `ItemId()`
- `ItemId(uint Value)`
- `static FromGuidBytes(ReadOnlySpan<byte> guid) -> ItemId` — The id the game gives the item with these GUID bytes (as stored in the game's data).
- `IsNone { get; } -> bool` — True for `ItemId.None`.
- `static readonly None -> ItemId` — No item (0).
- `Value { get; init; } -> uint` — The id; 0 is none.

## ItemInstanceRef — One particular item in the world (not an item type, which is `ItemId`, and not `Kiln.Blocks`' `ItemRef`, which names an item for a recipe): the item's entity and its...
- `ItemInstanceRef()`
- `ItemInstanceRef(EntityRef Entity, ItemId Item)`
- `Entity { get; init; } -> EntityRef` — The item's entity.
- `IsAlive { get; } -> bool` — Exactly the entity's `EntityRef.IsAlive`, nothing more.
- `IsNone { get; } -> bool` — True when this refers to no item entity.
- `Item { get; init; } -> ItemId` — The item's type.
- `static readonly None -> ItemInstanceRef` — No item.

## ItemPickerAttribute `0.2.82` — The entry holds one of the game's items, or a list of them, and Kiln's settings form picks it from the game's items instead of having the player type a name: the...
- `ItemPickerAttribute(params string[] categories)`
- `Categories { get; } -> IReadOnlyList<string>` — The item categories the picker offers, as given; empty: every item.

## KilnEvent — Base class of every event on Kiln's event bus (`Events`).

## KilnHopBudget `0.2.46` — A mod's own budget for its tasks' hops each world step (`KilnTaskContext.ToTick`, `KilnTaskContext.OnTick`, `KilnTaskContext.PostToTick` and their `WorldKind`...
- `ClientMilliseconds { get; init; } -> double` — Milliseconds of each client world step the mod's hops may take: above 0 and finite, no upper limit.
- `DisplayName { get; } -> string` — The budget as text, for logs and UI: "64 hops, 2/1/1 ms a step (server/client/menu)".
- `HopsPerStep { get; init; } -> int` — The most hops of the mod's tasks a step runs, in every world: at least 1, no upper limit.
- `MenuMilliseconds { get; init; } -> double` — Milliseconds of each main-menu UI frame the mod's hops may take: above 0 and finite, no upper limit.
- `ServerMilliseconds { get; init; } -> double` — Milliseconds of each server world step the mod's hops may take: above 0 and finite, no upper limit (a hop is never...

## KilnLanguage `0.2.11` — The language Kiln's own UI shows (the Kiln menu and its pages, Kiln's windows and toasts, the Keys page, the lines kiln-ui.dll adds to the game's menus) and when it...
- `static Changed -> Action?` — Kiln's texts changed: `KilnLanguage.Current` is another language (the player's setting, or the game's language while...
- `static Current { get; } -> string` — The language Kiln's UI shows now, as a lower-case tag (`"en-us"`, `"zh-cn"`, `"de"`): `ui.language`'s tag, or the...
- `static OverlayInEnglish { get; } -> bool` — True while Kiln's overlay shows its texts in English although `KilnLanguage.Current` is another language: the...
- `static Setting { get; } -> string` — kiln.json `ui.language` as set: `"auto"` or the tag the player chose.

## KilnLog — kiln.log lines written as Kiln itself (no mod name), for Kiln's own tool assemblies.
- `static Info(string text) -> void` — Writes an `LogLevel.Info` line to `kiln.log` as Kiln itself.
- `static Warn(string text) -> void` — Writes a `LogLevel.Warn` line to `kiln.log` as Kiln itself.

## KilnTask `0.2.10` — A task a mod started with `KilnTasks`: its state, its fault, a way to cancel it and to await it.
- `AsTask() -> Task` — A `Task` that ends as this task does (the same one on every call), for composition.
- `Cancel() -> void` — Asks the task to stop: a task that has not started never starts (`KilnTaskState.Cancelled`), a running one sees...
- `Fault { get; } -> Exception?` — The exception that ended the task when `KilnTask.State` is `KilnTaskState.Faulted`; null in every other state.
- `GetAwaiter() -> KilnTask.Awaiter` — The awaiter `await task` uses.
- `Name { get; } -> string` — The name the task was started with.
- `State { get; } -> KilnTaskState` — Where the task stands now.
- `Wait() -> void` — Blocks until the task has ended, then throws its fault (or its `OperationCanceledException` when it was cancelled).

## KilnTask.Awaiter `0.2.10` — Awaits a `KilnTask`.
- `GetResult() -> void` — Throws the task's fault or cancellation.
- `IsCompleted { get; } -> bool` — True once the task has ended.
- `OnCompleted(Action continuation) -> void` — Runs `continuation` once when the task has ended.
- `UnsafeOnCompleted(Action continuation) -> void` — As `Awaiter.OnCompleted`, without flowing the execution context.

## `KilnTask<T>` `0.2.10` — A `KilnTask` whose work returns a value: `T value = await task;`.
- `AsTask() -> Task<T>` — A `Task` that ends as this task does (the same one on every call), for composition.
- `GetAwaiter() -> KilnTask<T>.Awaiter` — The awaiter `await task` uses.
- `Result { get; } -> T` — The work's result once the task has `KilnTaskState.Completed`.

## `KilnTask<T>.Awaiter` `0.2.10` — Awaits a `KilnTask` for its result, as `Awaiter` does.
- `GetResult() -> T` — The result, or the task's fault or cancellation.
- `IsCompleted { get; } -> bool` — True once the task has ended.
- `OnCompleted(Action continuation) -> void` — Runs `continuation` once when the task has ended.
- `UnsafeOnCompleted(Action continuation) -> void` — As `Awaiter.OnCompleted`, without flowing the execution context.

## KilnTaskContext `0.2.10` — What a task's work gets from Kiln: its cancellation, and the ways back to a world's tick.
- `Cancellation { get; } -> CancellationToken` — Signalled when the task is cancelled: `KilnTask.Cancel`, or Kiln stopping it (its mod unloads, a world it hops to...
- `NextGateWindow() -> KilnTaskContext.GateWindow` — `await ctx.NextGateWindow()` continues the work on a worker after a later Post edge of the task's session of its...
- `NextGateWindow(WorldKind world) -> KilnTaskContext.GateWindow` — `KilnTaskContext.NextGateWindow` after a later step of the named world: `NextGateWindow(WorldKind.Client)` resumes...
- `OnTick<T>(WorldKind world, Func<T> apply) -> Task<T>` — `KilnTaskContext.OnTick` on the named world's tick: `await ctx.OnTick(WorldKind.Client, () => _view.Selected)`.
- `OnTick<T>(Func<T> apply) -> Task<T>` — Runs `apply` once on the tick of the task's world and gives its result back...
- `PostToTick(WorldKind world, Action apply) -> void` — `KilnTaskContext.PostToTick` to the named world's tick: `ctx.PostToTick(WorldKind.Client, () => _view.Show(marks))`.
- `PostToTick(Action apply) -> void` — Hands `apply` to the tick of the task's world without waiting for it: it runs once, before a coming step's Pre handlers.
- `TickWorld { get; } -> WorldKind` — The world the parameterless `KilnTaskContext.ToTick`, `KilnTaskContext.OnTick`, `KilnTaskContext.PostToTick` and...
- `ToTick() -> KilnTaskContext.TickHop` — `await ctx.ToTick()` continues the work on the tick of the task's world (`KilnTaskContext.TickWorld`), before that...
- `ToTick(WorldKind world) -> KilnTaskContext.TickHop` — `await ctx.ToTick(WorldKind.Client)`: `KilnTaskContext.ToTick` to the named world (the server world's tick, or the...

## KilnTaskContext.GateWindow `0.2.10` — The awaitable of `KilnTaskContext.NextGateWindow`.
- `GetAwaiter() -> KilnTaskContext.GateWindow.Awaiter` — The awaiter `await` uses.

## KilnTaskContext.GateWindow.Awaiter `0.2.10` — Awaits the next gate window.
- `GetResult() -> void` — Throws the task's `OperationCanceledException` when the task was cancelled or the session ended first.
- `IsCompleted { get; } -> bool` — Always false: the work always waits for a later Post edge.
- `OnCompleted(Action continuation) -> void` — Queues `continuation` for a worker after the next Post edge.
- `UnsafeOnCompleted(Action continuation) -> void` — As `Awaiter.OnCompleted`.

## KilnTaskContext.TickHop `0.2.10` — The awaitable of `KilnTaskContext.ToTick`.
- `GetAwaiter() -> KilnTaskContext.TickHop.Awaiter` — The awaiter `await` uses.

## KilnTaskContext.TickHop.Awaiter `0.2.10` — Awaits a hop to the tick.
- `GetResult() -> void` — Throws the task's `OperationCanceledException` when the hop could not run.
- `IsCompleted { get; } -> bool` — True only on this task's tick (no hop needed), while the task is not cancelled.
- `OnCompleted(Action continuation) -> void` — Queues `continuation` for the tick, whatever context is current.
- `UnsafeOnCompleted(Action continuation) -> void` — As `Awaiter.OnCompleted`.

## KilnTaskOptions `0.2.10` — How `KilnTasks.Run` runs a task.
- `KilnTaskOptions()`
- `KilnTaskOptions(bool LongRunning = false, KilnTaskPriority Priority = KilnTaskPriority.Normal)`
- `Deconstruct(out bool LongRunning, out KilnTaskPriority Priority) -> void`
- `Equals(KilnTaskOptions other) -> bool`
- `LongRunning { get; init; } -> bool` — The task gets a dedicated worker instead of one of the shared ones: for work that runs for seconds or loops until...
- `static operator !=(KilnTaskOptions left, KilnTaskOptions right) -> bool`
- `static operator ==(KilnTaskOptions left, KilnTaskOptions right) -> bool`
- `Priority { get; init; } -> KilnTaskPriority` — The task's place in the mod's own queue.

## KilnTaskPriority `0.2.10` — A task's place in its mod's own queue.
enum: Normal, Low, High

## KilnTaskQueueFullException `0.2.10` — The mod already holds as many tasks as Kiln allows one mod (1024 that have not ended).

## KilnTasks `0.2.10` — Runs a mod's heavy work off the game's tick, on Kiln's own worker threads: scans, path finding, planning, file and network IO, big calculations.
- `HopBudget { get; set; } -> KilnHopBudget?` `0.2.46` — This mod's own budget for its tasks' hops each world step (since 0.2.0-dev.32.18); null (the default) for Kiln's: 64...
- `Run(string name, Action<KilnTaskContext> work, KilnTaskOptions? options = null) -> KilnTask` — Starts `work` on a Kiln worker and returns at once.
- `Run(string name, Func<KilnTaskContext, Task> work, KilnTaskOptions? options = null) -> KilnTask` — Starts async `work` on a Kiln worker and returns at once.
- `Run<T>(string name, Func<KilnTaskContext, Task<T>> work, KilnTaskOptions? options = null) -> KilnTask<T>` — Starts async `work` with a result on a Kiln worker and returns at once...

## KilnTaskState `0.2.10` — Where a Kiln task stands (`KilnTask.State`).
enum: None, Queued, Running, Completed, Faulted, Cancelled

## KilnUnavailableException — A capability is off in this process: its service is not loaded, this game build lacks it, or it does not exist on this side.
- `KilnUnavailableException(string capability, string? reason = null, Exception? innerException = null)` — A new exception for `capability`.
- `Capability { get; } -> string` — The capability that is off.
- `Reason { get; } -> string?` — Why it is off; null when unknown.

## KnownModInfo `1.0.0` — One mod Kiln knows about across any loader (installed, switched on for this process, and version).
- `Aliases { get; init; } -> IReadOnlyList<string>` — Alternate ids the mod is known by (for example a folder name or profile id differing from its manifest id).
- `DisplayName { get; init; } -> string` — Display name of the mod; never null or empty (falls back to `KnownModInfo.Id`).
- `Id { get; init; } -> string` — The mod's id as its loader or profile knows it.
- `IsEnabled { get; init; } -> bool` — True when the mod is installed and switched on for this process (side and profile taken into account).
- `IsInstalled { get; init; } -> bool` — True when the mod's files are present on disk.
- `Loader { get; init; } -> ModLoader` — Which loader runs this mod.
- `LoaderName { get; init; } -> string` — Canonical lowercase loader name (for example `"kiln"`, `"shroudforge"`, `"eml"`).
- `Version { get; init; } -> string` — Reported version string, or empty when the mod declares none.

## `LibraryAnswer<T>` `0.2.64` — A provider can answer a request or refuse it.
- `static Accept(T value) -> LibraryAnswer<T>` — Return a value for Kiln to validate against the reply contract.
- `static Reject() -> LibraryAnswer<T>` — Decline the request without faulting the provider.

## LibraryAnswerExtensions `0.2.64` — Helpers for inspecting a `LibraryAnswer` returned by `LibraryOriginal.Invoke` inside an override handler.
- `static IsAccepted<T>(this LibraryAnswer<T> answer) -> bool` — True when `answer` carries an accepted reply value.
- `static IsRejected<T>(this LibraryAnswer<T> answer) -> bool` — True when `answer` is a deliberate domain refusal created with `LibraryAnswer.Reject`.
- `static TryGetValue<T>(this LibraryAnswer<T> answer, out T value) -> bool` — Read the accepted reply value if `answer` succeeded.

## `LibraryBinding<TRequest, TReply>` `0.2.64` — A call bound to this consumer and this provider generation.
- `Reason { get; } -> string` — Human-readable explanation of the current binding status.
- `Status { get; } -> LibraryStatus` — Current availability of this consumer's binding.
- `TryCall(LibraryWorld world, TRequest request) -> LibraryResult<TReply>` — Ask the bound provider once on the declared tick.

## LibraryBytes `0.2.64` — An immutable copy of a portable sequence.
- `LibraryBytes(ReadOnlySpan<byte> bytes)` — Copies up to 65,536 bytes.
- `Length { get; } -> int` — Number of bytes in this copy.
- `Span { get; } -> ReadOnlySpan<byte>` — Read-only view of the stored bytes with no additional copy.

## `LibraryCall<TRequest, TReply>` `0.2.64` — A generated description of a provider call.
- `LibraryCall()`
- `LibraryCall(string Id, string Contract)`
- `Contract { get; init; } -> string` — Canonical JSON for the exact input and output shapes and call policy.
- `Id { get; init; } -> string` — Provider-qualified member name from the contract.

## `LibraryChange<T>` `0.2.64` — Pass preserves the current value.
- `static Pass() -> LibraryChange<T>` — Keep the current value and continue to the next modifier.
- `static Refuse() -> LibraryChange<T>` — Stop the chain and return `LibraryStatus.Rejected` to its provider.
- `static Replace(T value) -> LibraryChange<T>` — Propose a new current value.

## `LibraryDecision<T>` `0.2.64` — Key for an ordered vote about one subject.
- `LibraryDecision()`
- `LibraryDecision(string Id, string Contract)`
- `Contract { get; init; } -> string` — Canonical JSON for the subject and decision policy.
- `Id { get; init; } -> string` — Provider-qualified decision name.

## `LibraryDecisionSource<T>` `0.2.64` — Provider handle for asking the registered voters about a subject.
- `Decide(LibraryWorld world, T subject) -> LibraryResult<bool>` — Ask voters.

## `LibraryGameChange<TRequest, TReply>` `0.2.64` — Verdict returned by a before-hook on a `LibraryGameFunction`.
- `static Cancel(TReply reply) -> LibraryGameChange<TRequest, TReply>` — Stop the before-chain and skip the override, original and after phases with a validated reply.
- `static Edit(TRequest request) -> LibraryGameChange<TRequest, TReply>` — Propose a replacement request for later hooks and the target function.
- `static Pass() -> LibraryGameChange<TRequest, TReply>` — Keep the current request unchanged and continue to the next before-hook.

## `LibraryGameFunction<TRequest, TReply>` `0.2.64` — Key for a library-owned game function that other mods can bind, call or hook through Kiln's community libraries registry.
- `LibraryGameFunction()`
- `LibraryGameFunction(string Id, string Contract)`
- `Contract { get; init; } -> string` — Canonical JSON for the input and output shapes, role, effect and allowed modes.
- `Id { get; init; } -> string` — Provider-qualified member name from the contract.

## `LibraryGameSource<TRequest, TReply>` `0.2.64` — Provider-owned handle for dispatching a `LibraryGameFunction` through Kiln's hook chain.
- `Dispatch(LibraryWorld world, TRequest request) -> LibraryResult<TReply>` — Dispatch an owner-initiated or game-initiated entry through the shared before, override, original, after and observe...
- `Reason { get; } -> string` — Human-readable explanation of the current source handle status.
- `Status { get; } -> LibraryStatus` — Current availability of this provider's source handle.

## `LibraryModifier<T, TValue>` `0.2.64` — Key for a rule that passes a value through a chain of ordered modifiers.
- `LibraryModifier()`
- `LibraryModifier(string Id, string Contract)`
- `Contract { get; init; } -> string` — Canonical JSON for the subject, value and composition policy.
- `Id { get; init; } -> string` — Provider-qualified modifier name.

## `LibraryModifierSource<T, TValue>` `0.2.64` — Provider handle for applying an ordered chain of changes to a value.
- `Apply(LibraryWorld world, T subject, TValue initial) -> LibraryResult<TValue>` — Start with `initial` and return the final accepted value or the reason the chain stopped.

## `LibraryNotice<T>` `0.2.64` — Key for a fact published by its declared provider to subscribed consumers.
- `LibraryNotice()`
- `LibraryNotice(string Id, string Contract)`
- `Contract { get; init; } -> string` — Canonical JSON for the notice payload and delivery policy.
- `Id { get; init; } -> string` — Provider-qualified notice name.

## `LibraryNoticeSource<T>` `0.2.64` — Provider handle for publishing facts to the listeners for one notice.
- `Publish(LibraryWorld world, T fact) -> LibraryStatus` — Deliver the fact synchronously in resolved order.

## `LibraryObservation<T>` `0.2.64` — Key for a copied value from a supported game operation.
- `LibraryObservation()`
- `LibraryObservation(string Id, string Contract)`
- `Contract { get; init; } -> string` — Canonical JSON for the copied value and allowed observation phase.
- `Id { get; init; } -> string` — Provider-qualified observation name.

## `LibraryOptional<T>` `0.2.64` — Presence is independent of the value.
- `LibraryOptional()`
- `LibraryOptional(T value)`
- `HasValue { get; } -> bool` — True when the field was supplied, including an explicitly supplied null.
- `Value { get; } -> T` — The supplied value.

## `LibraryOriginal<TRequest, TReply>` `0.2.64` — Single-use handle passed to the winning override of a `LibraryGameFunction`.
- `Invoke(TRequest request) -> LibraryAnswer<TReply>` — Run the provider's original implementation once on this thread during the winning override.

## LibraryOutcome `0.2.64` — Whether this attempt reached an implementation and produced a conclusive reply.
enum: NeverEntered, Completed, Uncertain

## LibraryReadiness `0.2.64` — A snapshot of this registration.
- `LibraryReadiness()`
- `LibraryReadiness(LibrarySubscriptionState State, long Revision, LibraryStatus Status, string Reason)`
- `Reason { get; init; } -> string` — Human-readable explanation of the current state.
- `Revision { get; init; } -> long` — Change marker local to this registration.
- `State { get; init; } -> LibrarySubscriptionState` — Lifecycle state when the snapshot was taken.
- `Status { get; init; } -> LibraryStatus` — Result code for operations depending on this listener.

## `LibraryResult<T>` `0.2.64` — A copied value or a bounded failure.
- `Outcome { get; } -> LibraryOutcome` — Check this before deciding how to handle an unavailable or stale result.
- `Reason { get; } -> string` — Human-readable explanation of the result, including interrupted calls.
- `Remedy { get; } -> string` — Suggested recovery step for the caller, or an empty string on success.
- `Status { get; } -> LibraryStatus` — Stable result code for this attempt.
- `Succeeded { get; } -> bool` — True when a validated reply is available through `LibraryResult.Value`.
- `Value { get; } -> T` — The validated reply.

## LibraryRole `0.2.64` — Which local world may execute the operation.
enum: None, Authority, Client

## LibraryStatus `0.2.64` — Failure codes are stable.
enum: Unavailable, Success, Rejected, Pending, UnauthorizedOrigin, EffectViolation, WrongRole, WrongThread, StaleGeneration, Reentrant, DepthExceeded, InvalidRequest, InvalidResponse, ProviderFault, ContractMismatch, QueueFull

## LibrarySubscription `0.2.64` — An owner-bound contribution.
- `Dispose() -> void` — Stop future delivery.
- `Readiness { get; } -> LibraryReadiness` — AcceptedPending transfers ownership.
- `Reason { get; } -> string` — Human-readable explanation of the registration status.
- `Status { get; } -> LibraryStatus` — Current registration status or the original reason a request was refused.

## LibrarySubscriptionState `0.2.64` — Lifecycle of a listener registration, including pending installation and retirement.
enum: Unavailable, AcceptedPending, Ready, Closing, Disabled, Stale

## LibraryVote `0.2.64` — Response of one decision listener.
enum: Pass, Allow, Deny

## LibraryWorld `0.2.64` — A world token belongs to one owner and one live role.
- `Equals(LibraryWorld other) -> bool` — Compares the issuing owner, epoch, role and status.
- `static operator !=(LibraryWorld left, LibraryWorld right) -> bool` — Whether the tokens differ in issuer, epoch, role or capture status.
- `static operator ==(LibraryWorld left, LibraryWorld right) -> bool` — Compare token identity without checking whether either token is still usable.
- `Role { get; } -> LibraryRole` — The world role for which the token was issued.
- `Status { get; } -> LibraryStatus` — Result of capturing the token.

## Lifecycle — Current lifecycle state, for mods that load late (hot reload) and missed the events.
- `static IsServerRunning { get; } -> bool` — True while the world is live (`ServerPhase.Running`).
- `static ModsLoaded { get; } -> bool` — True once `ModsLoadedEvent` fired (all mods found at start-up are loaded).
- `static Phase { get; } -> ServerPhase` — Where the server is in its life now.
- `static StartedAtStep { get; } -> ulong` — Server-world step at which `ServerStartedEvent` fired (0 before).

## Logger — Writes to `kiln/logs/kiln.log`, tagged with the mod's id.
- `Debug(string message) -> void` — Writes a `LogLevel.Debug` line.
- `Error(Exception e, string message) -> void` — Writes an `LogLevel.Error` line: the message, then the exception (its type, message and stack).
- `Error(string message) -> void` — Writes an `LogLevel.Error` line.
- `Info(string message) -> void` — Writes an `LogLevel.Info` line.
- `Warn(string message) -> void` — Writes a `LogLevel.Warn` line.
- `Write(LogLevel level, string message) -> void` — Writes a line at `level`.

## LogLevel — How severe a log line is: from `LogLevel.Error` (1, the most severe) to `LogLevel.Trace` (5, the finest detail).
enum: Error, Warn, Info, Debug, Trace

## LoopWait — A wait of the engine's event loop, about to happen (`Pacing.OnLoopWait`).
- `LoopWait()`
- `LoopWait(int Milliseconds, long LeftNanoseconds, LoopWaitKind Kind = LoopWaitKind.Handles)`
- `Kind { get; init; } -> LoopWaitKind` — Which wait.
- `LeftNanoseconds { get; init; } -> long` — The time left before the loop's deadline.
- `Milliseconds { get; init; } -> int` — What the game will wait: the time left, truncated to whole milliseconds.

## LoopWaitHandler — Runs on the thread that waits, just before the event loop waits.
- `Invoke(in LoopWait wait) -> void`

## LoopWaitKind — Which wait of the event loop.
enum: Handles, Messages

## Mod — Base class of a Kiln mod.
- `Context { get; } -> ModContext` — The mod's view of Kiln.
- `Log { get; } -> Logger` — Shortcut for `Context.Log`.
- `virtual OnBoot(BootContext boot) -> void` `0.2.3` — The mod's boot phase (its kiln.mod.json says `"boot": true` or `"required"`): called once per process, on the boot...
- `virtual OnGameTree(GameTreeContext context) -> void` `1.0.0` — Called once per process right after the game's base `SkillTreeResource` (including changes from ShroudForge, EML, or...
- `virtual OnLoad() -> void` — Called once after the mod is loaded.
- `virtual OnRegistry(RegistryContext context) -> void` `1.0.0` — Authors registry edits at the declared points (default: GameStart).
- `virtual OnUnload() -> void` — Called once before the mod is unloaded (server shutdown, reload, unload of a dependency, or disable).
- `Text(string key, params object?[] args) -> string` — A text of the mod, in the game's language (`Game.Language`): `Text("shop.buy")`, `Text("shop.price", 12)` for `{0}`...
- `TextIn(string language, string key, params object?[] args) -> string` — Like `Mod.Text` in another language (e.g. one a player chose in your own settings).
- `WorldConfig<T>(string? name = null) -> WorldConfig<T>` — The mod's settings for the world that is open: `WorldConfig<MySettings>().Value.Difficulty`.
