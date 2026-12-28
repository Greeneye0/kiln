# Api (Kiln.Api): part 1 of 4

## ActionKind `0.2.28` — What an action speed applies to (`Kiln.ActionSpeed`, in Kiln.Combat), and the kind of a held item (`GameInputSample.HeldKind`, in Kiln.Client).
enum: Melee, Bow, Tool, Staff `0.2.56`, Wand `0.2.56`

## AdvancedApiAttribute — Marks a low-level API whose behavior may change with game builds.

## AnyThreadAttribute — Safe to call from any thread.

## AttributeFormat `0.2.56` — What an attribute's number means, and so how it shows (`AttributeFormats.Display`, the way the game's Attributes screen shows it).
enum: Number, Points, Share, Multiplier, Percent, Susceptibility, Milliseconds, Seconds, MetersPerSecond

## AttributeFormats `0.2.56` — Values as the game's Attributes screen shows them.
- `static Display(AttributeFormat format, double value) -> string` — `value` in `format`: "120", "+10%", "+25%", "5%", "20%", "0.5 s", "4:00 min", "8 m/s".

## AttributeId `0.2.56` — One of the game's attributes: its id, FNV-1a-32 of the attribute's 16 GUID bytes (the number the game's attribute registry, its programs and `GameAttributes` carry).
- `AttributeId()`
- `AttributeId(uint Value)`
- `DisplayName { get; } -> string` — The name players see, never null or empty: the Attributes screen's label where the game has one (in the game's text...
- `DisplayNameIn(string? language) -> string` — The name in `language` ("de-de"; null or "" for the game's text language), as `AttributeId.DisplayName`.
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `AttributeId.DisplayName` comes from: `DisplayNameSource.Game` for the game's text of a screen label...
- `DisplayValue(double value) -> string` — A value of this attribute as the game's Attributes screen shows it ("+25%", "0.5 s", "8 m/s"), by its...
- `static FromGuidBytes(ReadOnlySpan<byte> guid) -> AttributeId` — The id the game gives the attribute with these 16 GUID bytes (as stored in the game's data).
- `Guid { get; } -> Guid` — The GUID that refers to this attribute in game data and in blocks: the game's own where its data names one, else a...
- `static implicit operator AttributeId(Guid attribute) -> AttributeId` — An attribute's GUID, hashed as the game hashes it (`AttributeId.Of`).
- `static implicit operator AttributeId(uint id) -> AttributeId` — An attribute id (`GameAttributes.Ids.X`).
- `static implicit operator uint(AttributeId id) -> uint` — The id, for every API that takes a `uint` attribute id.
- `Info { get; } -> AttributeInfo?` — The catalog record of this attribute (`GameAttributes`): its name, group, value type, format, GUID and where the...
- `IsKnown { get; } -> bool` — True when `AttributeId.Info` is known.
- `IsNone { get; } -> bool` — True for `AttributeId.None`.
- `Name { get; } -> string` — The game's debug name ("CritChance_Adder_Melee"), the `GameAttributes` member's name; "0x\<id>" for an id the...
- `static readonly None -> AttributeId` — No attribute (0).
- `static Of(Guid attribute) -> AttributeId` — The id the game gives the attribute with this GUID: FNV-1a-32 of its 16 bytes.
- `static Parse(string text) -> AttributeId` — An attribute named as text: its debug name (`"CritChance_Adder_Melee"`, any case), `"0xaca624c1"`, `"aca624c1"`...
- `static TryParse(string? text, out AttributeId id) -> bool` — `AttributeId.Parse` that answers false instead of throwing.
- `Value { get; init; } -> uint` — The id; 0 is none.

## AttributeInfo `0.2.56` — One of the game's attributes as Kiln's catalog knows it (`GameAttributes`, generated from the game by tools/typegen/attributes.py).
- `DisplayName { get; } -> string` — The name players see, never null or empty: the Attributes screen's label (the game's text, in its text language on a...
- `DisplayNameIn(string? language) -> string` — The name in `language` ("de-de"; null or "" for the game's text language): the game's text of the screen label in...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `AttributeInfo.DisplayName` comes from.
- `DisplayValue(double value) -> string` — A value of this attribute as the Attributes screen shows it (`AttributeFormats.Display`).
- `Format { get; } -> AttributeFormat` — What the number means and how it shows (`AttributeInfo.DisplayValue`).
- `Formula { get; } -> string?` — The game's formula of the slot, as text ("Clamp(((CritChance_Base * CritChance_Multiplier) + ...)"); null when the...
- `Group { get; } -> string` — The group: the ECS component the attribute lives in (`keen::ecs::<Group>`), named after its first attribute...
- `Guid { get; } -> Guid` — The GUID that refers to the attribute in game data and blocks (a stand-in when `AttributeInfo.GuidIsStandIn`).
- `GuidIsStandIn { get; } -> bool` — True when no game data names the attribute by GUID and `AttributeInfo.Guid` is Kiln's stand-in: 16 bytes with the...
- `Id { get; } -> AttributeId` — The attribute's id.
- `IsWhole { get; } -> bool` — True for whole-number attributes (`AttributeValueType.Int32` and `AttributeValueType.UInt32`): a modifier of one...
- `Name { get; } -> string` — The game's debug name ("CritChance_Adder_Melee"), also the `GameAttributes` member's name.
- `OnClient { get; } -> bool` — True when a joined client can see the value: the game sends it in NetworkPlayerAttributes (the Attributes screen).
- `OnPlayer { get; } -> bool` — True when players carry the attribute's group.
- `PlayerDefault { get; } -> double?` — The value on a fresh player (the game's player template, 1_Player) before gear, skills, buffs and the Flame level...
- `ScreenField { get; } -> string?` — The field of the game's Attributes screen component (keen::ecs::NetworkPlayerAttributes) that shows this attribute...
- `Slot { get; } -> int` — The attribute's slot in its group's component (0 is the group's own attribute, often computed from the others by...
- `ValueType { get; } -> AttributeValueType` — How the game stores the value.

## AttributeValueType `0.2.56` — How the game stores an attribute's value: its group's value type (every attribute of a group has the same).
enum: Int32, UInt32, Float32

## BootContext `0.2.3` — What `Mod.OnBoot` gets: the mod's boot-author frame.
- `GameData { get; } -> IReadOnlyGameData` — The offline view of the game's data.
- `Generation { get; } -> ulong` — The process's boot generation.
- `ModId { get; } -> string` — The author's mod id.
- `Roles { get; } -> BootRoles` — Every role the mod may take in this process.

## BootDataResult `0.2.3` — What `IReadOnlyGameData.Read` found.
- `BootDataResult(bool Ok, string? Reason, BootDataValue? Data)`
- `Data { get; init; } -> BootDataValue?` — The record.
- `Ok { get; init; } -> bool` — True when `BootDataResult.Data` holds the record.
- `Reason { get; init; } -> string?` — Why not, in plain words; null when `BootDataResult.Ok`.

## BootDataValue `0.2.3` — One record of the game's data as the offline view read it.
- `BootDataValue(Guid ResourceId, uint TypeHash, int Part, Json.JsonElement Value)`
- `Part { get; init; } -> int` — The resource part.
- `ResourceId { get; init; } -> Guid` — The resource it came from.
- `TypeHash { get; init; } -> uint` — The resource type's hash.
- `Value { get; init; } -> Json.JsonElement` — The whole record as camelCase JSON (detached: valid after the frame).

## BootIssue `0.2.3` — One issue of the boot generation.
- `BootIssue(string ModId, string Kind, string Key, string Phase, string Code, string Reason)`
- `Code { get; init; } -> string` — What happened: DuplicateDefinition, CallbackFailed, Dependency, PrepareRefused, ShadowedByFile, ...
- `Key { get; init; } -> string` — The definition's key, or empty.
- `Kind { get; init; } -> string` — The definition's kind (plural, as in blocks/*.json), or empty.
- `ModId { get; init; } -> string` — The mod it is about (empty: none).
- `Phase { get; init; } -> string` — Where it happened: stage, callback, prepare, commit.
- `Reason { get; init; } -> string` — In plain words.

## BootModReport `0.2.3` — A mod's boot state, its committed definitions (`kind/key`) and its issues.
- `BootModReport(string ModId, ulong Generation, BootModState State, IReadOnlyList<string> Definitions, IReadOnlyList<BootIssue> Issues)`
- `Definitions { get; init; } -> IReadOnlyList<string>` — What it staged and the generation holds, as `kind/key`.
- `Generation { get; init; } -> ulong` — The process's boot generation (0: none).
- `Issues { get; init; } -> IReadOnlyList<BootIssue>` — Its issues.
- `ModId { get; init; } -> string` — The mod.
- `State { get; init; } -> BootModState` — Its part in it.

## BootModState `0.2.3` — A mod's part in this process's boot generation (`Mods.BootState`).
enum: NotParticipating, Staged, Committed, ExcludedCallback, ExcludedDependency, RejectedPrepare, GenerationAborted, MissedPhase, ActivationFault

## BootRoles `0.2.3` — Where a boot author runs, as the boot graph resolved it (a game client authors for every role it may take).
enum: DedicatedServer, HostedServer, Client

## BootThreadOnlyAttribute `0.2.3` — Call this only inside `Mod.OnBoot`, on the boot thread, before the game's entry point (a boot-author frame); no tick, world or player exists there.

## BuffId `0.2.56` — A buff or debuff type: the game's BuffTypeId, FNV-1a-32 of the buff's 16 GUID bytes (the id the game's buff slots, saves and network carry, `GameBuffs.Ids.X`...
- `BuffId()`
- `BuffId(uint Value)`
- `DisplayName { get; } -> string` — The name players see for the buff, never null or empty: the game's text of its name (in the game's text language on...
- `DisplayNameIn(string? language) -> string` — The buff's name in `language` ("de-de"; null or "" for the game's text language), as `BuffId.DisplayName`.
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `BuffId.DisplayName` comes from (`DisplayNameSource.Derived` for `BuffId.None`).
- `static FromGuidBytes(ReadOnlySpan<byte> guid) -> BuffId` — The id the game gives the buff with these 16 GUID bytes (as stored in the game's data).
- `static implicit operator BuffId(Guid buff) -> BuffId` — A buff's GUID, hashed as the game hashes it (`BuffId.Of`).
- `static implicit operator BuffId(uint id) -> BuffId` — A buff id (`GameBuffs.Ids.X`, `EntityBuff.Id`).
- `static implicit operator uint(BuffId id) -> uint` — The id, for every buff API that takes a `uint`.
- `IsNone { get; } -> bool` — True for `BuffId.None`.
- `static readonly None -> BuffId` — No buff (0).
- `static Of(Guid buff) -> BuffId` — The id the game gives the buff with this GUID: FNV-1a-32 of its 16 bytes (the game hashes a buff reference and reads...
- `static Parse(string text) -> BuffId` — A buff named as text: `"0x5ac4f364"` (a `GameBuffs.X` constant), `"5ac4f364"`, `"buff_5ac4f364"` (kiln.gamedata's...
- `static TryParse(string? text, out BuffId id) -> bool` — `BuffId.Parse` that answers false instead of throwing.
- `Value { get; init; } -> uint` — The id; 0 is none.

## BuffSlots `0.2.56` — Where buffs sit on a character, as flags (the game's BuffSlotType: a food slot, the buffs, the debuffs, the rested slot, the terrain debuff slot).
enum: None, Food, Buff, Debuff, Rested, TerrainDebuff, All

## CancelableEvent — An event whose default outcome a handler can stop by setting `CancelableEvent.Canceled`.
- `Cancel() -> void` — Cancels the event: sets `CancelableEvent.Canceled`.
- `Canceled { get; set; } -> bool` — Set by a handler to stop the default outcome.
- `CanceledBy { get; } -> string?` — Who canceled it: the id of the mod whose handler set `CancelableEvent.Canceled` ("kiln" for Kiln's own handlers)...

## CancelableResultEvent — A `CancelableEvent` that also carries an `EventResult`.
- `Allow() -> void` — Sets `CancelableResultEvent.Result` to `EventResult.Allow`.
- `Decide(bool vanilla) -> bool` — The decision, with `vanilla` for `EventResult.Default`.
- `Deny() -> void` — Sets `CancelableResultEvent.Result` to `EventResult.Deny`.
- `Result { get; set; } -> EventResult` — The decision so far; `EventResult.Default` until a handler sets one.

## Capabilities — What works in this process, on this game build and side, and why something does not: one row per capability name, filled by the Kiln core (every sigdb feature, every...
- `static All { get; } -> IReadOnlyList<Capability>` — Every row, sorted by name (ordinal).
- `static Get(string name) -> Capability` — The row of `name`.
- `static Is(string name) -> bool` — Whether `name` works here: its row is `CapabilityState.Available`.
- `static IsHeld(string name) -> bool` `0.2.3` — Whether `name` is held back until its game test (`Capability.IsHeld`).
- `static Why(string name) -> string` — One sentence about `name` a mod can log: the name, the state, the reason in words, the reason code and who said so...

## Capability — One row of the capability registry: a name, whether it works, and why not.
- `Capability()`
- `Capability(string Name, CapabilityState State, CapabilityReason Reason, string ReasonText, string Source)`
- `IsAvailable { get; } -> bool` — `Capability.State` is `CapabilityState.Available`.
- `IsHeld { get; } -> bool` `0.2.3` — The capability is built but held back until it has been tested in a real game: it is `CapabilityState.Unavailable`...
- `Name { get; init; } -> string` — The capability's name: a sigdb feature (`items.fuel`), `kiln.<service>` for a service table being here...
- `Reason { get; init; } -> CapabilityReason` — Why it is off or pending; `CapabilityReason.None` when it works.
- `ReasonText { get; init; } -> string` — The reason in words, for a log line; empty when there is nothing to say (an available row may carry a note, such as...
- `SessionDependent { get; init; } -> bool` — The row depends on the session: it was reported `CapabilityState.Pending` at least once.
- `Source { get; init; } -> string` — Who made the report that is shown: `sigdb` (a feature row), `core` (a service row the core derived), else the...
- `State { get; init; } -> CapabilityState` — Whether it works.

## CapabilityChangedEvent — A row of the capability registry changed: posted on the bus (tick thread, at the start of the next step) for each row that is new, changed or removed.
- `Current { get; } -> Capability` — The row now.
- `Name { get; } -> string` — The capability's name.
- `Previous { get; } -> Capability` — The row before the change.

## CapabilityReason — Why a capability is off or pending (`Capability.Reason`).
enum: None, SymbolMissing, ServiceMissing, ServiceOlder, WrongSide, NeedsKilnClient, Policy, Faulted, Offline, Session, Unknown, Conflict `0.2.57`, NotApplicable `0.2.61`, Reserved `0.2.70`

## CapabilityReasons `0.2.61` — Names of `CapabilityReason` for players and logs.
- `static DisplayName(this CapabilityReason reason) -> string` — The reason's name for players, in English, never null or empty ("Symbol missing", "Not applicable", "Not in this...

## CapabilityState — Whether a capability works (`Capability.State`).
enum: Unavailable, Available, Pending

## CapacityChangedEvent `0.2.4` — A budget changed: its capacity, readiness or one of its counts.
- `Current { get; } -> CapacityInfo` — The budget now.
- `Previous { get; } -> CapacityInfo` — The budget before.
- `Quota { get; } -> string` — The quota's name: the capability row of the query that reads it (for example `gamedata.buff_budget`).

## CapacityInfo `0.2.4` — One budget: how much of a quota there is and who uses it.
- `CapacityInfo(uint Capacity, uint GameUsed, uint KilnUsed, uint Reserved, CapacityReadiness Readiness, bool Expanded, CapacityScope Scope, bool ExternalUsageUnknown, CapacityWorldToken? World, ulong Revision)`
- `Available { get; } -> uint?` — The room that is left, or null when the budget is not ready or its counts do not add up.
- `Capacity { get; init; } -> uint` — The quota.
- `Expanded { get; init; } -> bool` — The larger quota is really installed (not merely asked for in the configuration).
- `ExternalUsageUnknown { get; init; } -> bool` — Another loader's use could not be measured.
- `GameUsed { get; init; } -> uint` — What the game itself uses and Kiln cannot have.
- `KilnUsed { get; init; } -> uint` — What is in active use through Kiln: mods, Kiln's own services, other loaders' mods that register through Kiln.
- `Readiness { get; init; } -> CapacityReadiness` — Whether the counts are valid.
- `Ready { get; } -> bool` — True when the counts are valid.
- `Reserved { get; init; } -> uint` — Occupied for another reason: records kept for a mod that is gone, placeholders, room Kiln's services reserved and do...
- `Revision { get; init; } -> ulong` — The answering service's own counter: it rises whenever what it publishes changes, so two reads with the same...
- `Scope { get; init; } -> CapacityScope` — One budget for the process, or one per world.
- `World { get; init; } -> CapacityWorldToken?` — The world of a per-world budget; null for a process budget and when there is no world.

## CapacityQueryResult `0.2.4` — The answer of a budget query.
- `CapacityQueryResult(bool Ok, string? Reason, CapacityInfo Budget)`
- `Budget { get; init; } -> CapacityInfo` — The budget; its counts are 0 when it is not ready.
- `Ok { get; init; } -> bool` — True when `Budget` is ready.
- `Reason { get; init; } -> string?` — Null when `Ok`; else the name of `CapacityInfo.Readiness` (`NotReady`, `NoWorld`, `WorldEnded`...

## CapacityReadiness `0.2.4` — Whether a budget can be read now, and if not, why.
enum: NotReady, Ready, NoWorld, WorldEnded, UnknownExternalUsage, AccountingMismatch, NotFound

## CapacityScope `0.2.4` — Whether a budget is one for the process or one per world.
enum: Process, World

## CapacityWorldKind `0.2.4` — The world a per-world budget belongs to.
enum: Server, Client

## CapacityWorldToken `0.2.4` — Names one world of this process while it lives: its kind and the session's counter of that kind.
- `CapacityWorldToken()`
- `CapacityWorldToken(CapacityWorldKind Kind, uint Generation)`
- `Generation { get; init; } -> uint` — The session's counter of that kind; never 0 for a real world.
- `Kind { get; init; } -> CapacityWorldKind` — Which world.

## ClientMainThreadAttribute `0.2.3` — Runs on, or must be called from, the game client's main thread: the thread that runs the game's own UI frame and steps the client world.

## ClientOnlyAttribute — Works on a game client only.

## CollapsedAttribute `0.2.82` — The settings of this section start closed in Kiln's settings form: only the section's caption shows until the player opens it.

## Color `0.2.56` — An RGBA colour.
- `Color()`
- `Color(byte R, byte G, byte B, byte A = 255)`
- `A { get; init; } -> byte` — Alpha (opacity), 0 to 255.
- `B { get; init; } -> byte` — Blue, 0 to 255.
- `static readonly Black -> Color` — Black.
- `static readonly Cyan -> Color` — A light cyan.
- `Deconstruct(out byte R, out byte G, out byte B, out byte A) -> void`
- `Equals(Color other) -> bool`
- `static FromRgba(uint rgba) -> Color` — The colour from a value packed as `0xRRGGBBAA` (`Color.Rgba`).
- `G { get; init; } -> byte` — Green, 0 to 255.
- `static readonly Gray -> Color` — A light grey.
- `static readonly Green -> Color` — A soft green.
- `static operator !=(Color left, Color right) -> bool`
- `static operator ==(Color left, Color right) -> bool`
- `static readonly Orange -> Color` — An orange.
- `R { get; init; } -> byte` — Red, 0 to 255.
- `static readonly Red -> Color` — A soft red.
- `Rgba { get; } -> uint` — The colour packed as `0xRRGGBBAA`.
- `static readonly White -> Color` — White.
- `WithAlpha(byte a) -> Color` — The same colour with alpha `a` (0 to 255).
- `static readonly Yellow -> Color` — A soft yellow.

## CommentAttribute — Text written above a config entry or section (several lines: use \n).
- `CommentAttribute(string text)`
- `Text { get; } -> string` — The text; several lines separated by `\n`.

## Config — The registry of every loaded mod's configs (Forge's `ModLoadingContext.registerConfig` + `ConfigTracker`).
- `static All { get; } -> IReadOnlyList<ConfigFile>` — Every registered config, by id.
- `static Directory { get; } -> string` — The folder of the config files: the profile's configDir (KILN_PATH_CONFIG), else `kiln/config`.
- `static Find(string id) -> ConfigFile?` — A config by id ("mymod", "mymod-server"), or null.
- `static Register<T>(ConfigKind kind = ConfigKind.Common, string? name = null) -> ModConfig<T>` — Registers the calling mod's config of type `T` and loads it: the file...
- `static RegisterWorld<T>(string? name = null) -> WorldConfig<T>` — Registers the calling mod's per-world config of type `T`: one file for each world, in the world's sidecar folder...
- `static Schema() -> Json.Nodes.JsonArray` — Schema and values of every config, as one JSON array.

## ConfigChangedEvent — A config's values changed while the server runs (not raised for the first load).
- `Changed { get; } -> IReadOnlyList<string>` — Key paths ("pvp.enabled") whose running value changed.
- `Config { get; } -> ConfigFile` — The config that changed.
- `Has(string path) -> bool` — True when the key path (compared without regard to case) is in `ConfigChangedEvent.Changed`.
- `ModId { get; } -> string` — The id of the mod that registered the config ("kiln" for Kiln's own).
- `PendingRestart { get; } -> IReadOnlyList<string>` — Key paths marked `RequiresRestartAttribute` whose file value changed: the running value stays until the mod reloads.
- `Source { get; } -> ConfigChangeSource` — What changed the config.

## ConfigChangeSource — What changed a config.
enum: File, Api, Server, World

## ConfigCondition `0.2.82` — What a setting needs to be used (`ShowWhenAttribute`): another setting of the same config and the values it may have.
- `ConfigCondition(string Path, IReadOnlyList<object> Values, bool Greyed)`
- `Greyed { get; init; } -> bool` — Keep the setting visible and grey it out while it is unused.
- `Holds(object? value) -> bool` — Whether `value` is one of `ConfigCondition.Values`.
- `Path { get; init; } -> string` — The other setting's key path in the config ("fountain.motion").
- `Values { get; init; } -> IReadOnlyList<object>` — The values it needs, any one of them, of the type its `ConfigEntry.Value` has.

## ConfigEntry — One entry of a config, as of now.
- `ConfigEntry(string Path, string Type, string? Comment, object? Default, object? Value, object? FileValue, double? Min, double? Max, IReadOnlyList<string> Options, bool RequiresRestart, bool Synced)`
- `Comment { get; init; } -> string?` — The text of the entry's `CommentAttribute`; null when it has none.
- `Default { get; init; } -> object?` — The default value.
- `FileValue { get; init; } -> object?` — The value in the file; it differs from `Value` while a restart is pending.
- `FromServer { get; init; } -> bool` — The running value came from the server (client side, while connected; see `ConfigFile.IsFromServer`).
- `Max { get; init; } -> double?` — The highest allowed value; null when there is none.
- `Min { get; init; } -> double?` — The lowest allowed value of a number or duration (its `RangeAttribute`); null when there is none.
- `Options { get; init; } -> IReadOnlyList<string>` — The names an enum entry (or a list of enums) accepts; empty for any other entry.
- `Path { get; init; } -> string` — The dotted key path ("pvp.enabled").
- `PendingRestart { get; } -> bool` — True when the file's value differs from the running one, so the change waits for a reload or restart.
- `Personal { get; init; } -> string?` `0.2.56` — The author's `PersonalAttribute` hint on the entry, a section around it or the config class: null when there is...
- `Preview { get; init; } -> ConfigPreview?` `1.0.0` — The setting's optional local PNG or sprite-sheet preview (`PreviewImageAttribute`); null when none is declared or...
- `PreviewFor(string option) -> ConfigPreview?` `1.0.0` — The preview declared on enum `option` (matched by option name, case-insensitive), or `ConfigEntry.Preview` when the...
- `RequiresRestart { get; init; } -> bool` — The entry has `RequiresRestartAttribute`.
- `ServerReads { get; init; } -> bool` `0.2.74` — The entry is marked `[Personal(ServerReads = true)]`: a player's game sends its value to the server it joins, whose...
- `ShowWhen { get; init; } -> IReadOnlyList<ConfigCondition>` `0.2.82` — What the entry needs to be used (`ShowWhenAttribute`): the conditions of the sections around it, the outermost...
- `SoftMax { get; init; } -> bool` `0.2.26` — The high end of the entry's `RangeAttribute` is soft (`RangeAttribute.SoftMax`): `ConfigEntry.Max` is where a slider...
- `SoftMin { get; init; } -> bool` `0.2.26` — The low end of the entry's `RangeAttribute` is soft (`RangeAttribute.SoftMin`): `ConfigEntry.Min` is where a slider...
- `Step { get; init; } -> double?` `0.2.17` — The slider step of the entry's `RangeAttribute` (`[Range(min, max, step)]`): editors move a slider from...
- `Synced { get; init; } -> bool` — The entry is marked `SyncedAttribute` (or sits in a section that is).
- `Type { get; init; } -> string` — "bool", "int", "float", "string", "enum", "duration" or "list\<...>".
- `Unit { get; init; } -> string?` `1.0.0` — The unit of an "int" or "float" entry (`RangeAttribute.Unit`: "m", "%"), trimmed; null when it has none or it was...
- `Value { get; init; } -> object?` — The running value.

## ConfigFile — A registered config file (see `Config`).
- `Changed -> Action<ConfigChangedEvent>?` — Raised on the tick thread after values changed (file edit or `ConfigFile.Set`), in the context of the mod that added...
- `Entries { get; } -> IReadOnlyList<ConfigEntry>` — Every entry with its running and file value.
- `FilePath { get; } -> string` — Full path of the JSONC file.
- `Get(string path) -> object?` — The running value at `path`. unknown path
- `Id { get; } -> string` — The file name without ".json": "\<modid>", "\<modid>-server", "\<modid>-\<name>".
- `IsFromServer(string path) -> bool` — Whether `path`'s running value is the server's (see `ConfigFile.ServerValues`).
- `IsUsed(string path, Func<string, object?>? valueOf = null) -> bool` `0.2.82` — Whether the entry at `path` is used now (`ShowWhenAttribute`): every condition in its `ConfigEntry.ShowWhen` holds...
- `Kind { get; } -> ConfigKind` — The kind of config: where it applies and which file it is.
- `LastError { get; } -> string?` — Why the last read of the file was refused (bad JSON), or null.
- `LastWriteError { get; } -> string?` `0.2.3` — Why the last write of the file failed ("cannot write", the file and the reason: a read-only folder, a full disk), or...
- `LoadedAt { get; } -> DateTime?` — When the file was last read (UTC); null before.
- `ModId { get; } -> string` — The mod that registered it ("kiln" for Kiln's own).
- `PendingRestart { get; } -> IReadOnlyList<string>` — Key paths waiting for a restart (file value differs from the running value).
- `PerWorld { get; } -> bool` — The config belongs to a world (`Config.RegisterWorld`): its file lies in the world's sidecar folder beside...
- `PlayerValue(EntityId player, string path) -> object?` `0.2.74` — Server side: what `player` has for the entry at `path`, which must be marked `[Personal(ServerReads = true)]`.
- `PlayerValue<TValue>(EntityId player, string path) -> TValue` `0.2.74` — `ConfigFile.PlayerValue` as `TValue`, the entry's own type.
- `PlayerValueSource(EntityId player, string path) -> PlayerSettingSource` `0.2.74` — Where `ConfigFile.PlayerValue` takes its answer from for `player`: their game, the declared default, or the server's...
- `Reload() -> void` — Reads the file now (Kiln also does this by itself when the file changes).
- `Save() -> void` — Writes the running values into the file (after the mod changed its `Value` in code).
- `Schema() -> Json.Nodes.JsonObject` — The schema and values as JSON (for the dashboard and an in-game editor).
- `SchemaJson(bool indented = true) -> string` — `ConfigFile.Schema` as JSON text, indented unless `indented` is false.
- `SchemaSnapshot() -> Json.Nodes.JsonObject` — The offline schema snapshot (schema/config-schema.schema.json): `ConfigFile.Schema` without values, for the launcher...
- `ServerValues { get; } -> IReadOnlyList<string>` — Client side: the key paths whose running value is the server's ([Synced] entries of a server or common config, while...
- `Set(string path, object? value) -> void` — Like `ConfigFile.TrySet`, but throws `ArgumentException` when the value is refused.
- `SnapshotPath { get; } -> string` — `<configDir>/.schema/<id>.json` (contracts.md 5.5).
- `SyncedValuesJson() -> string` — The values marked `SyncedAttribute`, as JSON.
- `TrySet(string path, object? value, out string error) -> bool` — Changes one entry: validates it (out of range is refused, not clamped), applies it (unless it requires a restart...
- `Type { get; } -> Type` — The config class.
- `ValuesJson(bool syncedOnly = false) -> string` — The running values as a JSON object (only `SyncedAttribute` entries with `syncedOnly`): what a server would send its...
- `Warnings { get; } -> IReadOnlyList<string>` — Corrections made at the last read (out-of-range values clamped, bad values replaced).
- `WorldId { get; } -> string?` — Per-world configs: the id of the world whose file is loaded, or null (no world open yet).

## ConfigIgnoreAttribute — Not part of the config file.

## ConfigKeyAttribute — The JSON key of an entry (default: the member name in camelCase).
- `ConfigKeyAttribute(string key)`
- `Key { get; } -> string` — The JSON key.

## ConfigKind — Where a config applies (Forge's `ModConfig.Type`).
enum: Common, Server, Client

## ConfigPreview `1.0.0` — Validated display metadata for a setting or choice preview image in Kiln's Settings inspector (`PreviewImageAttribute`): a normalized mod-relative PNG path and, for...
- `ConfigPreview(string Path)`
- `DisplayName { get; } -> string` — A never-null human-readable description of this preview asset, suitable for diagnostics.
- `FrameCount { get; init; } -> int` — Number of frames in the sprite sheet (row-major, left-to-right, top-to-bottom); 0 for a static image.
- `FrameHeight { get; init; } -> int` — Height of one sprite-sheet frame in pixels; 0 for a static image.
- `FramesPerSecond { get; init; } -> double` — Playback rate in frames per second; 0 for a static image.
- `FrameWidth { get; init; } -> int` — Width of one sprite-sheet frame in pixels; 0 for a static image.
- `IsSpriteSheet { get; } -> bool` — True when this preview describes a sprite sheet rather than a static image.
- `Path { get; init; } -> string` — Normalized mod-relative path to the PNG asset using `/` separators.

## DecisionCompletedEvent `0.2.4` — Posted once for every decision when it has ended, in the Pre of a later step than the one that held the action: whatever the handlers of the cancelable event said...
- `DecisionCompletedEvent(DecisionResult result)`
- `Involves(EntityId entity) -> bool`
- `Result { get; } -> DecisionResult` — How the decision ended.

## DecisionId `0.2.4` — Names one decision (a held action a mod may allow or refuse) for as long as the process runs: the server world's epoch and the request's number in it.
- `DecisionId()`
- `DecisionId(ulong WorldEpoch, ulong Request)`
- `Request { get; init; } -> ulong` — The request's number, never 0, never reused in this process.
- `WorldEpoch { get; init; } -> ulong` — Counts the server worlds of this process, from 1.

## DecisionResult `0.2.4` — The end of one decision.
- `DecisionResult(DecisionId Id, DecisionTerminal Status, EntityId Subject, EntityId Actor, int? RequestedHealth, int? HealthBefore, int? AppliedHealth, string? Reason)`
- `Actor { get; init; } -> EntityId` — The entity that acted (the player picking up), or `EntityId.None`.
- `AppliedHealth { get; init; } -> int?` — The health read back afterwards.
- `HealthBefore { get; init; } -> int?` — The health read right before the answer was carried out.
- `Id { get; init; } -> DecisionId` — The decision.
- `Ok { get; } -> bool`
- `Reason { get; init; } -> string?` — Why, when not `DecisionResult.Ok`.
- `RequestedHealth { get; init; } -> int?` — The health a canceling handler asked for.
- `Status { get; init; } -> DecisionTerminal` — How it ended.
- `Subject { get; init; } -> EntityId` — The entity the action was about (the dying entity, the item on the ground, the player).

## Decisions `0.2.4` — Decisions: things the game is about to do that a mod may refuse (a death, a walk-over pickup, an equipment change).
- `static ReevaluatePickup(EntityId drop, EntityId receiver) -> PickupReevaluationResult` — Asks again about walk-over pickups that were refused (or allowed) for their current exposure: each exposure of...

## DecisionTerminal `0.2.4` — How a decision ended.
enum: Allowed, Prevented, AlreadyAlive, StaleEntity, NoPositiveRange, WriteRefused, TimeoutReleased, CapabilityReleased, SourceChanged, QueueDropped, WorldEnded

## DefinitionRefusalCode `0.2.4` — Why a definition was refused, as a value a mod can branch on.
enum: None, CapacityExceeded, UnknownBase, IdCollision, NameTaken, RegistryClosed, NoWorld, NotReady, StorageFailure, NotFound, OwnerInactive, RegistrationFailedRetained, Superseded, Removed, GameRefused

## DefinitionRegistrationChangedEvent `0.2.4` — A registration changed: a definition was registered, stored for the next start, refused after it had a receipt, or a stored one was settled at this start.
- `Current { get; } -> DefinitionRegistrationResult` — The registration now (its id, definition, kind, state, room, reason and revision).
- `ModId { get; } -> string` — The mod that owns the definition.
- `PreviousSlotsConsumed { get; } -> uint` — The room it occupied before.
- `PreviousState { get; } -> DefinitionRegistrationState?` — Its state before; null when it had no receipt.
- `World { get; } -> CapacityWorldToken?` — The world it belongs to, for a per-world registry; else null.

## DefinitionRegistrationKind `0.2.4` — The kinds of definition that register with a result.
enum: Vfx, Buff, BuildingMaterialPool

## DefinitionRegistrationOptions `0.2.4` — Options of a result-bearing definition call.
- `DefinitionRegistrationOptions(DefinitionTiming Timing = DefinitionTiming.RequireRegistered)`
- `Timing { get; init; } -> DefinitionTiming` — What the call may settle for.

## DefinitionRegistrationResult `0.2.4` — The answer of a result-bearing definition call, and of a receipt query.
- `DefinitionRegistrationResult(bool Ok, string? Reason, DefinitionRefusalCode Code, Guid RegistrationId, Guid Definition, DefinitionRegistrationKind Kind, DefinitionRegistrationState State, uint SlotsConsumed, ulong SnapshotRevision, IReadOnlyList<string> Warnings)`
- `Code { get; init; } -> DefinitionRefusalCode` — Why, as a value; `DefinitionRefusalCode.None` when `Ok`.
- `Definition { get; init; } -> Guid` — The definition's GUID.
- `Kind { get; init; } -> DefinitionRegistrationKind` — What was defined.
- `Ok { get; init; } -> bool` — True for `DefinitionRegistrationState.Registered` and `DefinitionRegistrationState.AcceptedNextStart`.
- `Reason { get; init; } -> string?` — Null when `Ok`; else why, in words.
- `RegistrationId { get; init; } -> Guid` — The receipt: stable for the same mod, kind, definition and content.
- `SlotsConsumed { get; init; } -> uint` — The room this definition occupies now (not an increase: a repeated call returns the same number); 0 when stored for...
- `SnapshotRevision { get; init; } -> ulong` — The service revision the answer was committed in (`CapacityInfo.Revision` of the same service).
- `State { get; init; } -> DefinitionRegistrationState` — What became of it.
- `Warnings { get; init; } -> IReadOnlyList<string>` — Things the author should know that did not stop it.

## DefinitionRegistrationState `0.2.4` — What became of a definition.
enum: Refused, Registered, AcceptedNextStart, Retained

## DefinitionTiming `0.2.4` — What a definition call may settle for.
enum: RequireRegistered, AllowNextStart

## DisplayNames `0.2.32` — Display names: what Kiln's types answer as `DisplayName` (since 0.2.0-dev.31.35).
- `static FromDebugName(string? debugName) -> string` — A readable name made from a game debug name: `"Material_T2_Ore_Copper"` is `"Copper Ore (T2)"`...

## DisplayNameSource `0.2.32` — Where a `DisplayName` came from.
enum: Derived, Game, Catalog, Mod

## EcsProgramBinding `0.2.4` — The outcome of `EcsPrograms.TryBind`.
- `EcsProgramBinding(bool Ok, string? Reason, WorldKind World, IDisposable? Handle)`
- `Handle { get; init; } -> IDisposable?` — The binding: dispose it to unbind (the mod's unload does too).
- `Ok { get; init; } -> bool` — True when the callback is bound and the world that runs now took the program, or no world of that kind runs yet (the...
- `Reason { get; init; } -> string?` — Why not, in words; null when `Ok`.
- `World { get; init; } -> WorldKind` — The world it was bound for.

## EcsProgramCallback — A worker-thread ECS update.
- `Invoke(EcsProgramContext context) -> void`

## EcsProgramContext — Access declared by this program.
- `ClientIncarnation { get; } -> uint` `1.0.0` — As `EcsPrograms.ClientIncarnation` for this row.
- `EmitEvent(string name, ReadOnlySpan<byte> data) -> bool` — Sends an exact event payload through a declared output stream.
- `Entity { get; } -> EntityId` — The entity the callback runs for; none for a system program.
- `QueueAdd(EntityId entity, string component, ReadOnlySpan<byte> data) -> bool` — Adds component bytes at the end of this step.
- `QueueRemove(EntityId entity, string component) -> bool` — Removes a component at the end of this step.
- `ReadEvents(string name) -> byte[][]` — A copy of each event in this declared input stream, in queue order.
- `TryGet<T>(out T value, bool template = false) -> bool` `0.2.2` — `EcsProgramContext.TryRead` for a generated component type (`Kiln.Ecs.Health`): the declared name is the type's.
- `TryGetOther<T>(EntityId entity, out T value) -> bool` `0.2.2` — `EcsProgramContext.TryReadOther` for a generated component type.
- `TryGetWritable<T>(out T value) -> bool` `0.2.10` — `EcsProgramContext.TryReadWritable` for a generated component type (`Kiln.Ecs.SlotAttachment`): the declared name is...
- `TryRead<T>(string component, out T value, bool template = false) -> bool` — Reads a declared read component of the current entity.
- `TryReadOther<T>(EntityId entity, string component, out T value) -> bool` — Reads another entity through an otherRead declaration.
- `TryReadWritable<T>(string component, out T value) -> bool` `0.2.10` — Reads a declared write component of the current entity: its value now, before (or after) this call's...
- `TrySet<T>(T value) -> bool` `0.2.2` — `EcsProgramContext.TryWrite` for a generated component type.
- `TrySetOther<T>(EntityId entity, T value) -> bool` `0.2.2` — `EcsProgramContext.TryWriteOther` for a generated component type.
- `TryWrite<T>(string component, T value) -> bool` — Writes a declared write component of the current entity.
- `TryWriteOther<T>(EntityId entity, string component, T value) -> bool` — Writes another entity through an otherWrite declaration, marking replication/save dirtiness with the game's job tracker.
- `World { get; } -> WorldKind` `0.2.4` — The world this call runs in: `WorldKind.Server`, or for a client binding `WorldKind.Client` / `WorldKind.Prediction`.

## EcsProgramRefusedEvent `0.2.4` — A client world refused one of the calling mod's bound programs (a name that world's maps lack, a full program table, a fault of its callback there, its managed...
- `Key { get; } -> string` — Its key in the mod's kiln.programs.json.
- `ModId { get; } -> string` — The mod whose program it is.
- `Reason { get; } -> string` — Why, in kiln.world's words ("events_in: unknown event 'StopGuardingEvent'").
- `World { get; } -> WorldKind` — The world that refused it (`WorldKind.Client`, or `WorldKind.Prediction` for a prediction program, which lives in...

## EcsPrograms — Callbacks bound to scheduler declarations in the mod's kiln.programs.json.
- `static Available { get; } -> bool` — Whether boot declarations and callback binding work on this build.
- `static Bind(string key, EcsProgramCallback callback) -> IDisposable` — Binds one declaration belonging to the calling mod.
- `static ClientIncarnation(EntityId entity) -> uint` `1.0.0` — The current life of an id in this PC's client world.
- `const ClientWorldCapability = "world.programs.client" -> string` `0.2.4` — The capability of `EcsPrograms.TryBind` for a client's worlds.
- `static SupportsOtherWrites { get; } -> bool` — Whether tracked other-entity writes work on this build.
- `static TryBind(string key, EcsProgramCallback callback, WorldKind world) -> EcsProgramBinding` `0.2.4` — Binds the calling mod's declaration `key` of its kiln.programs.json to `callback` for the world of `world`.

## EmfLua `0.2.64` — Versioned functions and notifications this mod shares with installed EMF Lua scripts.
- `static AllExports { get; } -> IReadOnlyList<EmfLuaExportInfo>` `1.0.0` — Every loaded mod's EMF Lua exports (`EmfLua.Provide`, `EmfLua.Hook`), by mod id, then in each mod's declaration...
- `Exports { get; } -> IReadOnlyList<EmfLuaExportInfo>` `1.0.0` — This mod's exports as they are now (`EmfLua.Provide` and `EmfLua.Hook`), in the order they were declared: name...
- `static FindExport(string name, int major, LibraryRole role = LibraryRole.Authority) -> EmfLuaExportInfo?` `1.0.0` — The export `name` (the full name, `mod:member`, as Lua scripts name it) of major `major` and `role`, as its mod...
- `Hook(string member, int major, LibraryRole role = LibraryRole.Authority) -> EmfLuaHook` — Declares a notification channel.
- `Provide(string member, int major, Func<string, Json.JsonElement, Json.JsonElement> handler, LibraryRole role = LibraryRole.Authority) -> void` — Exposes a function to local Lua mods.

## EmfLuaExportInfo `1.0.0` — One export a mod shares with EMF Lua scripts (`EmfLua.Provide` or `EmfLua.Hook`) as Kiln keeps it now: its name, version, role and whose it is, never the handler...
- `DisplayName { get; init; } -> string` — Whose and which, for a player or an admin: "\<holder>: \<member> v\<major>", the holder being the mod's name (its id...
- `Hook { get; init; } -> bool` — A notification channel (`EmfLua.Hook`) rather than a function (`EmfLua.Provide`).
- `Major { get; init; } -> int` — The major version it was declared with.
- `Member { get; init; } -> string` — The member as given to `EmfLua.Provide` or `EmfLua.Hook` (`api.quote`).
- `Mine { get; init; } -> bool` — The mod whose code reads declared it (the same mod load).
- `Mod { get; init; } -> string` — The id of the mod that declared it (an export is always a mod's).
- `Name { get; init; } -> string` — The full name Lua scripts call it by: the mod's id, a colon and `EmfLuaExportInfo.Member` (`example:api.quote`).
- `Role { get; init; } -> LibraryRole` — The role it was declared for: `LibraryRole.Authority` (the server world's side) or `LibraryRole.Client`.

## EmfLuaHook `0.2.64` — One explicitly published, versioned notification for the bundled EMF Lua host.
- `Publish(Json.JsonElement value) -> bool` — Queues a copy for local Lua listeners on the same world.

## EntityId — A server-world entity id.
- `EntityId()`
- `EntityId(uint Value)`
- `IsNone { get; } -> bool` — True for `EntityId.None`.
- `IsPlayer { get; } -> bool` — True for ids 1 to 1023, the engine's range for player entities.
- `static readonly None -> EntityId` — No entity (0).
- `Value { get; init; } -> uint` — The id; 0 is none.

## EntityRef — An entity as it was when it was captured: its id and the spawn serial it had then.
- `EntityRef()`
- `EntityRef(EntityId Id, ulong Serial)`
- `HasSerial { get; } -> bool` — True when the ref carries a serial.
- `Id { get; init; } -> EntityId` — The entity id.
- `static implicit operator EntityId(EntityRef r) -> EntityId` — The entity id, for every API that takes an `EntityId`.
- `IsAlive { get; } -> bool` — True while the id still belongs to the spawn this ref captured.
- `IsNone { get; } -> bool` — True when this refers to no entity.
- `static readonly None -> EntityRef` — No entity.
- `static Of(EntityId entity) -> EntityRef` — Captures the entity's current serial.
- `Serial { get; init; } -> ulong` — An opaque serial from Kiln's identity sources: a player's session, an item's stamp, the entity's spawn stamp, or...

## EventEntityKey `0.2.4` — Which life of an entity id an event is about.
- `EventEntityKey()`
- `EventEntityKey(uint Entity, bool HasSpawnTime, ulong SpawnTime, ulong LifeSerial, ulong PlayerHandle, ulong JoinedStep)`
- `Entity { get; init; } -> uint` — The entity id.
- `HasSpawnTime { get; init; } -> bool` — False for a player that is told apart by its session alone; then `SpawnTime` is 0 and means nothing.
- `JoinedStep { get; init; } -> ulong` — The step at which Kiln saw the player join; 0 for anything else.
- `LifeSerial { get; init; } -> ulong` — Kiln's serial of this life, unique in this process.
- `PlayerHandle { get; init; } -> ulong` — A player's connection handle; 0 for anything else.
- `SpawnTime { get; init; } -> ulong` — The entity's spawn time as the game stores it.

## EventFilter `0.2.2` — What a subscription receives (`Events.On`).
- `Entities { get; init; } -> IReadOnlySet<EntityId>?` — Only events about one of these entities (the event type must be an `IEntityEvent`).
- `static ForEntities(IEnumerable<EntityId> entities) -> EventFilter` — Events about any of `entities`.
- `static ForEntity(EntityId entity) -> EventFilter` — Events about `entity` only: every event that names it (`IEntityEvent.Involves`).
- `Passes(KilnEvent ev) -> bool` — Whether `ev` passes this filter.

## EventHandlerInfo — A row of `Diagnostics.Handlers`.
- `EventHandlerInfo(string Event, string Owner, string Handler, EventPriority Priority, bool ReceiveCanceled, EventHandlerStats Stats)`
- `Event { get; init; } -> string` — The event type's full name.
- `Handler { get; init; } -> string` — "Type.Method" of the handler.
- `Owner { get; init; } -> string` — The id of the mod that subscribed ("kiln" for Kiln's own code).
- `Priority { get; init; } -> EventPriority` — Where the handler runs.
- `ReceiveCanceled { get; init; } -> bool` — Whether it also runs for canceled events.
- `Stats { get; init; } -> EventHandlerStats` — The time it has used.

## EventHandlerStats — Time spent in one handler since it subscribed (or since `Diagnostics.ResetStats`).
- `EventHandlerStats()`
- `EventHandlerStats(long Calls, double TotalMs, double MaxMs, int Faults)`
- `AverageMs { get; } -> double` — `EventHandlerStats.TotalMs` divided by `EventHandlerStats.Calls`; 0 before the first call.
- `Calls { get; init; } -> long` — How many times the handler ran.
- `Faults { get; init; } -> int` — The exceptions it threw.
- `MaxMs { get; init; } -> double` — The longest single call, in milliseconds.
- `TotalMs { get; init; } -> double` — The time spent in it, in milliseconds.

## EventPriority — Order in which handlers run.
enum: Highest, High, Normal, Low, Lowest, Monitor

## EventResult — Outcome of an event that asks for a decision (Forge's `Event.Result`).
enum: Default, Allow, Deny

## Events — Kiln's event bus, shared by all mods and services (Forge's `EVENT_BUS`).
- `static Enqueue(KilnEvent ev) -> void` — Posts `ev` on the tick thread at the start of the next step.
- `static HasSubscribers(Type type) -> bool` — Whether anything listens for events of `type`.
- `static HasSubscribers<T>() -> bool` — Whether anything listens for `T` (or a base class of it).
- `const MaxDepth = 32 -> int` — How deep posts inside handlers may nest before `Events.Post` refuses (a loop between handlers).
- `const MaxFaults = 5 -> int` — A handler is removed after this many exceptions.
- `static On<T>(Action<T> handler, EventFilter filter, EventPriority priority = EventPriority.Normal, bool receiveCanceled = false) -> EventSubscription` `0.2.2` — Subscribes `handler` to the events of `T` that pass `filter`: with `EventFilter.Entities`, only events about one of...
- `static On<T>(Action<T> handler, EventPriority priority = EventPriority.Normal, bool receiveCanceled = false) -> EventSubscription` — Subscribes `handler` to `T` and every event derived from it.
- `static Post<T>(T ev) -> T` — Runs every handler for `ev` in priority order (then subscription order) and returns it, so the poster can read...
- `static Register(object target) -> IReadOnlyList<EventSubscription>` — Subscribes every `SubscribeAttribute` method of `target` (instance and static methods of its type; pass a `Type` for...
- `static Subscriptions { get; } -> IReadOnlyList<EventSubscription>` — All active subscriptions (diagnostics).
- `static Unregister(object target) -> int` — Removes every subscription `Events.Register` made for `target`.
