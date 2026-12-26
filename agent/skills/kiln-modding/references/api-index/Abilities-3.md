# Abilities (Kiln.Abilities): part 3 of 3

## ImpactStartingEvent — Before an instance's first run (Forge-style "per cast" tweak): the instance exists with the game's config values and has not run yet; handlers change its variables...
- `Cancel() -> void` `0.2.33` — Cancels the instance before its first run (the entity is destroyed), told to the Gate as this mod's write of...
- `GetFloat(string key) -> float?` — A 4-byte variable read as a float (`key` as for `ImpactInstance.Find`); null when the program has no such variable.
- `Impact { get; } -> ImpactRef` — The instance that is about to run for the first time.
- `Instance { get; } -> ImpactInstance` — The instance, to read or write its variables before its first run.
- `RootIsPlayer { get; } -> bool` — True when the instance's root (the caster) is a player.
- `Scale(string key, float factor) -> bool` — Multiplies a float variable (e.g. "AttackMod", "NoiseRange").
- `Set(string key, object value) -> bool` — Sets a variable from a value (float, int, bool, `TimeSpan`, `Guid`, `DamageSetup` or byte[]), converted to the...
- `SetFloat(string key, float value) -> bool` — Writes a float variable.
- `Step { get; } -> ulong` — The step the instance was created in.
- `TemplateName { get; } -> string?` — The entity's template name (looked up now); null when the entity is gone.

## ImpactTracker `0.2.56` — A mod's track of an impact program's or template's instances (`Impacts.Track`).
- `Active { get; } -> bool` — False once disposed (or once its mod unloaded).
- `AutoRelease { get; } -> bool` — Kiln ends this track's orphans whose impact entity is gone by itself.
- `AutoReleaseAfter { get; } -> TimeSpan` — After how long.
- `DisplayName { get; } -> string` — The name of what it tracks, never null or empty: the template's name, a name Kiln ships for the program, else one...
- `Dispose() -> void` — Stops the track and its clean-up.
- `Key { get; } -> Guid` — The program's or template's GUID the track covers.
- `Live() -> IReadOnlyList<ImpactInstanceInfo>` — Its live instances now (`Impacts.Live` of `ImpactTracker.Key`).
- `Orphaned -> Action<ImpactOrphanedEvent>?` — One of its instances was seen orphaned (`ImpactOrphanedEvent`), in this mod's context.
- `Released -> Action<ImpactReleasedEvent>?` — Its clean-up ended one of its instances (`ImpactReleasedEvent`), in this mod's context.

## ImpactTrackOptions `0.2.56` — Options of a track (`Impacts.Track`).
- `AutoRelease { get; init; } -> bool` — True: Kiln ends this track's orphans whose impact entity is gone by itself, through the game's end path (the track's...
- `AutoReleaseAfter { get; init; } -> TimeSpan` — How long an instance must have been orphaned before `ImpactTrackOptions.AutoRelease` ends it (0: as soon as Kiln...

## ImpactValueType — What a variable holds, from its engine type.
enum: Bytes, UInt32, Int32, Float, Bool, Time, Entity, Float3, Guid, Damage

## ImpactVariable — A program variable.
- `ImpactVariable(int Index, uint NameHash, uint ConfigId, uint Type, int Size, int Offset, string Name)`
- `Alias { get; } -> string` — The name without the "::value" suffix and node prefixes ("NoiseRange", "Damage1").
- `ConfigId { get; init; } -> uint` — The config id that binds the variable to a config value; 0 when it is not bound.
- `Index { get; init; } -> int` — Its index (handle 0xFFFF0000 | index).
- `Name { get; init; } -> string` — Debug name, e.g. "NoiseRange::value".
- `NameHash { get; init; } -> uint` — The hash of the variable's name.
- `Offset { get; init; } -> int` — Where the variable sits in the instance's variable data, in bytes.
- `Size { get; init; } -> int` — The variable's size in bytes.
- `Type { get; init; } -> uint` — The engine's type hash (`ImpactVariable.ValueType` sorts the common ones).
- `ValueType { get; } -> ImpactValueType` — What the variable holds, from its type and size.

## ImpactVariableChangedEvent `0.2.2` — A mod changed a variable of a live Impact instance (`ImpactInstance.Write`, `ImpactInstance.Set` and the typed setters).
- `ImpactId { get; } -> uint` — The instance's id (`ImpactInstance.ImpactId`).
- `Instance { get; } -> ImpactInstance` — The instance, to read the value now.
- `Involves(EntityId entity) -> bool` — Whether the event is about `entity` (the instance's self).
- `Origin { get; } -> string` — The id of the mod that made the change ("" when Kiln made it for no mod).
- `ProgramId { get; } -> uint` — Its program.
- `Self { get; } -> EntityId` — Its self entity.
- `Variable { get; } -> string` — The variable's name.

## ItemUseResult `0.2.13` — What `Abilities.UseItem` did.
enum: Started, NotConsumable, NotOwnSlot, EmptySlot, SlotChanged, NotAPlayer, Dead, NotReady, Busy, ServerOnly

## NativeArg `0.2.4` — One argument of a typed native declaration (`Natives.DeclareTyped`), in ECALL order: argument 0 is the value the program pushes last.
- `NativeArg()`
- `NativeArg(string Type, NativeArgDirection Direction = NativeArgDirection.In, bool Optional = false, bool Raw = false, int Size = 0)`
- `Deconstruct(out string Type, out NativeArgDirection Direction, out bool Optional, out bool Raw, out int Size) -> void`
- `Direction { get; init; } -> NativeArgDirection` — What the native does with it (documentation; every argument is checked alike).
- `Equals(NativeArg other) -> bool`
- `static operator !=(NativeArg left, NativeArg right) -> bool`
- `static operator ==(NativeArg left, NativeArg right) -> bool`
- `Optional { get; init; } -> bool` — The program may leave it not connected (0).
- `Raw { get; init; } -> bool` — It takes a raw integer the program pushes (a literal), not only a variable.
- `Size { get; init; } -> int` — The variable's size in bytes; 0 = the size of `Type` when Kiln knows it, else any.
- `Type { get; init; } -> string` — The impact type name of the variable the program must pass: "sint32", "uint32", "float32", "bool", "Time"...

## NativeArgDirection `0.2.4` — What a native does with an argument (`NativeArg`).
enum: In, Out, InOut

## NativeAttachment `0.2.4` — A handler attached with `Natives.Attach`: its `NativeAttachment.State`; Dispose to detach.
- `Dispose() -> void` — Detaches it: from the next call on the handler is not called.
- `State { get; } -> NativeAttachmentState` — Where it stands now (any thread).

## NativeAttachmentState `0.2.4` — Where an attachment stands (`NativeAttachment.State`).
enum: Gone, Pending, Active, Off

## NativeCall — A synchronous call of a wrapped vanilla native, on the game's job thread inside the sim step.
- `ArgCount { get; } -> int` — The number of arguments of the call.
- `Bytes(int i) -> Span<byte>` — The bytes of argument i's variable, or empty (not connected, out of range).
- `CallOriginal() -> void` — Runs the game's native now with the current arguments (once).
- `Cancel() -> void` — The native does not run and the program gets 0 (applyDamage: no hit; applyBuff: no buff).
- `Decided { get; } -> bool` — The game's native ran (or a handler returned a value): later handlers see the outcome.
- `GetEntity(int i) -> EntityId` — `NativeCall.GetU32` as an entity id.
- `GetFloat(int i) -> float` — The variable's first 4 bytes as a float; 0 when the argument is not a variable of at least 4 bytes.
- `GetU32(int i) -> uint` — The variable's first 4 bytes as an unsigned integer; 0 when the argument is not a variable of at least 4 bytes.
- `ImpactId { get; } -> uint` — The id of the instance whose program made the call.
- `IsConnected(int i) -> bool` — True when argument `i` is a variable handle, not 0 or a raw value.
- `Native { get; } -> uint` — The native's hash: FNV-1a-32 of its name (`Natives.NameOf` gives the name).
- `ProgramId { get; } -> uint` — The id of that instance's program.
- `Raw(int i) -> uint` — Argument `i` as passed: a variable handle (0xFFFF0000|index), 0 (not connected) or a raw value.
- `ResultValue { get; } -> byte` — The value the program gets so far: the game's native's result, or the value a handler returned.
- `Return(byte value) -> void` — The native does not run; the program gets `value`.
- `Self { get; } -> EntityId` — The entity the program runs on.
- `SetFloat(int i, float v) -> bool` — Writes a float into a 4-byte variable.
- `SetU32(int i, uint v) -> bool` — Writes an unsigned integer into a 4-byte variable.
- `Site { get; } -> uint` — The call-site id of the call in the program.
- `VariableType(int i) -> uint` — The type hash of the variable argument `i` names; 0 when it is not a variable.

## NativeContext `0.2.4` — The call an `ImpactNativeAttribute` method answers (its optional first parameter, `in NativeContext ctx`): which instance, program and call site.
- `ImpactId { get; } -> uint` — The program instance's id.
- `Post(Action action) -> void` — Runs `action` on the tick thread before the next step's Pre handlers, as the native's mod (its...
- `Program { get; } -> uint` — The calling program's id (FNV-1a-32 of its GUID).
- `Root { get; } -> EntityId` — The instance's root entity (whose cast, hit or spawn it belongs to): the root of its `ImpactHierarchy`, read through...
- `Self { get; } -> EntityId` — The instance's own entity.
- `Site { get; } -> uint` — The ECALL's call-site id.
- `TryRead<T>(EntityId entity, out T value) -> bool` — Reads component `T` of another entity (or the instance's own) through impact_simulation's own accessors (its...
- `TryWrite<T>(EntityId entity, in T value) -> bool` — Writes component `T` of another entity through impact_simulation's own other_write accessor with the job's tracker...

## NativeHandler — A managed native: returns the value the program's ECALL pushes (0..255).
- `Invoke(NativeInvocation call) -> byte`

## NativeInvocation — A call of a managed Kiln native (tick thread, the step after the program called it).
- `ArgCount { get; } -> int` — The number of arguments of the call.
- `GetBool(int i) -> bool` — Argument `i` as a bool: the variable's first byte is not 0, or the raw argument is not 0.
- `GetBytes(int i) -> byte[]?` — The bytes of the variable argument `i` names; null when it is not a variable.
- `GetEntity(int i) -> EntityId` — Argument `i` as an entity id (read like `NativeInvocation.GetInt`).
- `GetFloat(int i) -> float` — Argument `i` as a float: the variable's first 4 bytes, or the raw argument when it is not a variable.
- `GetInt(int i) -> int` — Argument `i` as an int: the variable's first 4 bytes, or the raw argument when it is not a variable.
- `Impact { get; } -> ImpactRef` — The instance whose program made the call.
- `Instance { get; } -> ImpactInstance` — The live instance, to read or write the program's variables.
- `IsVariable(int i) -> bool` — True when argument `i` is a variable handle (0xFFFF0000|index), not 0 or a raw value.
- `Name { get; } -> string` — The native's name.
- `Raw(int i) -> uint` — Argument i as passed: a handle 0xFFFF0000|index, 0 (not connected) or a raw value.
- `SetBool(int i, bool value) -> bool` — Writes a bool into the variable argument `i` names, converted to its type.
- `SetEntity(int i, EntityId value) -> bool` — Writes an entity id into the variable argument `i` names.
- `SetFloat(int i, float value) -> bool` — Writes a float into the variable argument `i` names, converted to its type.
- `SetInt(int i, int value) -> bool` — Writes an int into the variable argument `i` names, converted to its type.
- `Site { get; } -> uint` — The ECALL's call-site id (unique per call site; the editor node id).
- `Variable(int i) -> ImpactVariable?` — The variable argument i names (null for a raw value or a variable index out of range).

## NativeParameter `0.2.4` — One parameter of an `ImpactNativeAttribute` native (`NativeRef`): its C# name and its typed declaration.
- `NativeParameter(string Name, NativeArg Arg)`
- `Arg { get; init; } -> NativeArg` — Its type, size, direction and flags.
- `Name { get; init; } -> string` — The parameter's name in the C# method (what Blocks bind by).

## NativeRef `0.2.4` — A mod's own `ImpactNativeAttribute` native, as the build generated it (`Natives.<Name>`): its name, its parameters and, once Kiln registered it (at the first tick...
- `NativeRef(string name, NativeParameter[] parameters)` — Generated code: one per [ImpactNative] method.
- `FullName { get; } -> string?` — "\<modid>.\<Name>" once registered; null before.
- `HashFor(string modId) -> uint` — The hash a program's ECALL names for this native in mod `modId` (FNV-1a-32 of "\<modid>.\<Name>").
- `Name { get; } -> string` — The native's name without the mod id.
- `Parameters { get; } -> IReadOnlyList<NativeParameter>` — The parameters in ECALL order (argument 0 first).
- `Register(NativeSyncHandler thunk) -> NativeResult` — Generated code: registers the native for the mod whose code runs (its typed declaration, then `Natives.RegisterSync`).
- `Registration { get; } -> NativeResult?` — The registration's result; null until Kiln registered it.

## NativeRegistrationRefusedEvent `0.2.4` — A synchronous native that `Natives.RegisterSync` accepted before the server world existed, and that the world's setup then refused (posted in the next tick; tick thread).
- `Hash { get; } -> uint` — FNV-1a-32 of `NativeRegistrationRefusedEvent.Name`.
- `Name { get; } -> string` — "\<modid>.\<Name>".
- `Reason { get; } -> string` — Why.

## NativeResult `0.2.4` — What `Natives.RegisterSync` did: `NativeResult.Ok` with the native's `NativeResult.Hash`, or the game-state limit that refused it (`NativeResult.Reason`: Kiln's...
- `NativeResult(bool Ok, string? Reason, uint Hash)`
- `Hash { get; init; } -> uint` — FNV-1a-32 of the full name (what a program's ECALL names), also when refused.
- `Ok { get; init; } -> bool` — The native is registered.
- `Reason { get; init; } -> string?` — Why not; null when `Ok`.

## NativeStage `0.2.4` — Where an attached handler runs in a native call (`Natives.Attach`).
enum: Before, Instead, After

## NativeState `0.2.4` — Where a Kiln native stands (`Natives.StateOf`).
enum: None, Waiting, Live, Refused, Dead

## NativeSyncHandler `0.2.4` — A synchronous Kiln native (`Natives.RegisterSync`): runs inside the program's ECALL, on the thread that runs the game's Impact programs, and returns the value the...
- `Invoke(ref NativeCall call) -> byte`

## NativeUsage `0.2.56` — How Kiln's natives stand in the game's native registry (`Natives.Usage`, since 0.2.0-dev.32.37).
- `NativeUsage(int KilnNatives, int KilnNativeLimit, int Routers, int Routes, int RegistryKeys, int RegistryKeyLimit, int GameKeys, IReadOnlyDictionary<string, int> PerMod, long RoutedCalls, long RouteMisses, long RouteArgcRefused)`
- `GameKeys { get; init; } -> int` — The game's own natives among them (107).
- `KilnNativeLimit { get; init; } -> int` — The slots Kiln has for them (3936), for every mod together; no limit per mod.
- `KilnNatives { get; init; } -> int` — Kiln natives registered now, Kiln's own and every mod's (taken-off ones not counted).
- `PerMod { get; init; } -> IReadOnlyDictionary<string, int>` — Kiln natives per mod id ("kiln" for Kiln's own), from their "\<modid>.\<Name>" names.
- `RegistryKeyLimit { get; init; } -> int` — The keys the registry takes (128: half its capacity; the game cannot grow it).
- `RegistryKeys { get; init; } -> int` — Keys in the server world's native registry now (0 before the world).
- `RegistryKeysFree { get; } -> int` — Keys the registry still takes: what is left for routers of argument counts no program uses yet.
- `RouteArgcRefused { get; init; } -> long` — Router calls of a native registered again with another argument count than the calling program was checked against...
- `RoutedCalls { get; init; } -> long` — Calls the routers handed to a Kiln native so far.
- `RouteMisses { get; init; } -> long` — Router calls with no native to hand them to (a native only declared and not registered yet): answered 0x1F.
- `Routers { get; init; } -> int` — Kiln's routers made: one per argument count that registered programs use; each is a key of the registry once the...
- `Routes { get; init; } -> int` — Call sites of Kiln natives in the programs Kiln registered (each distinct native and site once).

## NativeWrapHandler — A handler of `Natives.Wrap`: runs synchronously on the game's job thread for every call of the wrapped native.
- `Invoke(ref NativeCall call) -> void`

## OfferedGem `0.2.7` — One gem an offer listed: its token (Kiln's, unguessable), the gem, its slot and level when offered.
- `OfferedGem(ulong Token, ItemInstanceRef Gem, SlotId Slot, int Level)`
- `Gem { get; init; } -> ItemInstanceRef` — The gem item.
- `Level { get; init; } -> int` — Its level when it was offered.
- `Slot { get; init; } -> SlotId` — Its slot in the container that was offered from.
- `Token { get; init; } -> ulong` — Kiln's token for the offered gem; it cannot be guessed.

## `Optional<T>` `0.2.4` — An argument of an `ImpactNativeAttribute` method that the program may leave not connected (0): `Optional.HasValue` false then.
- `Optional()` — A connected argument.
- `Optional(T value)` — A connected argument.
- `GetValueOrDefault(T fallback = default(T)) -> T` — The value, or `fallback` when the argument is not connected.
- `HasValue { get; } -> bool` — The program connected the argument.
- `Value { get; } -> T` — The value.

## PreviewEffect `0.2.34` — One input of a preview: included in its numbers, or named as left out with the reason.
- `PreviewEffect(string Id, string DisplayName, DisplayNameSource DisplayNameSource, PreviewEffectKind Kind, bool Included, string Detail)`
- `Detail { get; init; } -> string` — What it adds, or why it is left out.
- `DisplayName { get; init; } -> string` — Its name for players, never null or empty.
- `DisplayNameSource { get; init; } -> DisplayNameSource` — Where `DisplayName` comes from.
- `Id { get; init; } -> string` — Kiln's id of the thing (an items or perks registry id, or a kind such as `caster.attributes`).
- `Included { get; init; } -> bool` — True when the numbers include it.
- `Kind { get; init; } -> PreviewEffectKind` — What kind of input it is.

## PreviewEffectKind `0.2.34` — What a preview took into account, or names as left out.
enum: Staff, Spell, Perk, Gem, CasterAttributes, Talent, Buff, Target

## PreviewGap `0.2.34` — Why a `PreviewValue` has no number.
enum: None, NotMapped, NotApplicable

## PreviewValue `0.2.34` — One number of a preview with its unit, or the reason it has none.
- `PreviewValue()`
- `PreviewValue(double? Value, string Unit, PreviewGap Gap, string? Why)`
- `Gap { get; init; } -> PreviewGap` — None, or why there is no number.
- `HasBounds { get; } -> bool` `1.0.0` — True when `PreviewValue.Min` or `PreviewValue.Max` carries a proven bound.
- `Known { get; } -> bool` — True when `PreviewValue.Value` is a number.
- `Max { get; init; } -> double?` `1.0.0` — Exact proven upper bound when `PreviewValue.Value` is a gap (for example, at most `floor(lifetime / timer) + 1` hits...
- `Min { get; init; } -> double?` `1.0.0` — Exact proven lower bound when `PreviewValue.Value` is a gap (for example, at least 1 hit in a bounded zone or at...
- `Unit { get; init; } -> string` — What it counts (`damage points per hit`, `probability (0-1)`, `s`, ...).
- `Value { get; init; } -> double?` — The number; null when `Gap` says why not.
- `Why { get; init; } -> string?` — The reason in words; null when there is a number.

## PushBack `0.2.56` — How hard a hit pushes what it hits back.
enum: None, VerySmall, Small, Normal, Big, VeryBig, PullSmall, PullNormal

## RawAttribute `0.2.4` — On a `uint` parameter of an `ImpactNativeAttribute` method: the program may pass a raw integer (a literal) as well as a variable.

## SequenceCostEvent `0.2.61` — A sequence is about to play on an actor that is not a player (a villager, an NPC, a creature) through `Abilities.PlaySequence` or `Abilities.TryPlaySequence`, nothing...
- `Actor { get; } -> EntityId` — The actor the sequence plays on (not a player).
- `Consumes { get; } -> bool` — True when an event of the sequence consumes an item (a shot's spawn takes one of the ammunition, else the used...
- `DisplayName { get; } -> string` — The sequence's name players would read: its readable debug name (`DisplayNames.FromDebugName`), else the GUID; never...
- `Involves(EntityId entity) -> bool` — Whether the event is about `entity`: the actor (subscribe with `EventFilter.Entities` to see only your own villagers).
- `Options { get; set; } -> SequenceOptions` — The options the sequence will play with: the caller's, as earlier handlers left them.
- `PaysUsageCost { get; } -> bool` — True when a PayUsageCost event of the sequence consumes its cost item (the item used up, as a repair kit is), as...
- `Sequence { get; } -> Guid` — The sequence (its ActorSequenceResource GUID).
- `WhenStarted(Action paid) -> void` — Runs `paid` once the sequence has started (`SequencePlayResult.Started`), and never when it does not play: a later...

## SequenceDroppedEvent `1.0.0` — A sequence triggered through `Abilities.PlaySequence` or `Abilities.TryPlaySequence` was dropped by the game one or a few simulation steps later...
- `Actor { get; } -> EntityId` — The actor whose sequence was dropped.
- `DisplayName { get; } -> string` — The sequence's readable name, or its GUID/id; never null or empty.
- `Involves(EntityId entity) -> bool` — Whether this event is about `entity`.
- `Reason { get; } -> string` — Why the game dropped the sequence.
- `Sequence { get; } -> Guid` — The sequence GUID passed to the play call (empty if unknown).
- `SequenceId { get; } -> uint` — FNV-1a of the ActorSequenceResource GUID.
- `Step { get; } -> ulong` — Server step in which the drop was observed.
- `StepsWaited { get; } -> int` — Simulation steps waited before the drop was observed.
- `TriggerTime { get; } -> long` — The trigger's ECS time in nanoseconds.

## SequenceEndedEvent — An actor's sequence ended (replaced by none or by another sequence).
- `Actor { get; } -> EntityId` — The actor whose sequence ended.
- `Duration { get; } -> TimeSpan` — Wall time it was seen running.
- `Sequence { get; } -> uint` — The sequence that ended: FNV-1a of the ActorSequenceResource GUID (`Abilities.IdOf`).

## SequenceItem `0.2.61` — An item of the actor's own inventory a sequence plays with (`SequenceOptions.UsedItem`, `SequenceOptions.Ammunition`): its slot, and the item expected there.
- `SequenceItem(SlotId Slot, ItemId Item)`
- `DisplayName { get; } -> string` — The item's name players see; never null.
- `static From(InventorySlot slot) -> SequenceItem` — The item in a slot as `Items.Read` gave it.
- `Item { get; init; } -> ItemId` — The item expected in that slot (the call is refused when the slot holds another).
- `Slot { get; init; } -> SlotId` — A slot of the actor's own inventories (`InventorySlot.Slot` of `Items.Read`).

## SequenceOptions — How `Abilities.PlaySequence` starts a sequence.
- `AbortCurrent { get; init; } -> bool` — Abort the actor's current sequence (trigger ExternalAbortAndOverride, as fall damage does); false = ExternalTrigger...
- `Ammunition { get; init; } -> SequenceItem?` `0.2.61` — The used item's ammunition, from the actor's own inventory (arrows for a bow): the trigger context's...
- `static readonly Default -> SequenceOptions` — Abort what the actor is doing (ExternalAbortAndOverride), hold the keep-alive states.
- `HoldInputs { get; init; } -> bool` — Hold the states the sequence's KeepAlive and Loop events wait for (InRangeCombat, InRangeCombatShooting, ...: what a...
- `static readonly Queue -> SequenceOptions` — ExternalTrigger (the trigger the game's emotes use), hold the keep-alive states.
- `UsedItem { get; init; } -> SequenceItem?` `0.2.61` — The item the sequence plays with, from the actor's own inventory (a bow, a staff): the trigger context's used item...
- `UsedItemPaysCost { get; init; } -> bool` `0.2.61` — The used item is the trigger context's cost item too, as the game's hand use makes it: the sequence's PayUsageCost...

## SequencePlayRecord `1.0.0` — What happened to the latest sequence played on an actor through `Abilities.PlaySequence` or `Abilities.TryPlaySequence` (`Abilities.LastSequencePlay`).
- `SequencePlayRecord(EntityId Actor, Guid Sequence, uint SequenceId, long TriggerTime, SequencePlayStatus Status, string Reason, int StepsWaited, ulong Step)`
- `Actor { get; init; } -> EntityId` — The actor the sequence was played on.
- `DisplayName { get; } -> string` — The sequence's readable name, or its GUID/id; never null or empty.
- `Reason { get; init; } -> string` — Why the game dropped the sequence (empty unless `SequencePlayStatus.Dropped`).
- `Sequence { get; init; } -> Guid` — The sequence GUID passed to the call (empty when unknown).
- `SequenceId { get; init; } -> uint` — FNV-1a of the ActorSequenceResource GUID.
- `Status { get; init; } -> SequencePlayStatus` — Whether the sequence is still pending, started, or was dropped by the game.
- `Step { get; init; } -> ulong` — Server step when the outcome was recorded.
- `StepsWaited { get; init; } -> int` — Simulation steps waited until the outcome was decided.
- `TriggerTime { get; init; } -> long` — The trigger's ECS time in nanoseconds.

## SequencePlayResult `0.2.61` — What `Abilities.TryPlaySequence` did.
enum: Started, NotPlayed, Refused, NotOwnSlot, EmptySlot, OtherItem, AmmunitionNotOwnSlot, AmmunitionEmptySlot, AmmunitionOtherItem, Dead, Busy, ServerOnly, CostRefused, RequirementsNotMet `1.0.0`

## SequencePlayStatus `1.0.0` — Where a sequence started through `Abilities.PlaySequence` or `Abilities.TryPlaySequence` stands.
enum: Pending, Started, Dropped

## SequenceStartedEvent — An actor started an action sequence (attack, spell cast, ability, hit reaction ...): its `Actor.sequenceRuntimeId` changed.
- `Actor { get; } -> EntityId` — The actor that started the sequence.
- `CallIndex { get; } -> int` — The sequence's call index (`Abilities.SequenceOf`).
- `Sequence { get; } -> uint` — FNV-1a of the ActorSequenceResource GUID (`Abilities.IdOf`).
- `TriggerTime { get; } -> long` — The sequence's trigger time, in ECS nanoseconds (`Abilities.SequenceOf`).

## SocketedGem `0.2.5` — A gem in a socket: the carrier item, the gem item and its level.
- `SocketedGem()`
- `SocketedGem(ItemInstanceRef Carrier, ItemId Gem, int Level)`
- `Carrier { get; init; } -> ItemInstanceRef` — The item that holds the socket.
- `Gem { get; init; } -> ItemId` — The gem item in the socket.
- `Level { get; init; } -> int` — The gem's level.

## SpecialAbilityFull `0.2.56` — One "special ability full" notification the game sent (or was made to send by `SpecialAbility.Fire`).
- `DisplayName { get; } -> string` — A readable summary for tools and logs.
- `Entity { get; init; } -> EntityId` — The entity whose focus filled (`EntityId.None` when the game reported none).
- `Equals(SpecialAbilityFull other) -> bool`
- `Fired { get; init; } -> bool` — True when a `SpecialAbility.Fire` request made the game's test pass (the value stayed below the max).
- `Max { get; init; } -> int` — The max the game compared with.
- `static operator !=(SpecialAbilityFull left, SpecialAbilityFull right) -> bool`
- `static operator ==(SpecialAbilityFull left, SpecialAbilityFull right) -> bool`
- `Previous { get; init; } -> int` — Focus at the start of the step.
- `Sequence { get; init; } -> ulong` — 1, 2, ... in the order the notifications were taken (`SpecialAbility.CopyRecent`).
- `Value { get; init; } -> int` — Focus after the step's gains (as the game wrote it).
- `World { get; init; } -> SpecialAbilityWorld` — Where the game's update ran.

## SpecialAbilityFullEvent `0.2.56` — Posted on the tick thread for each `SpecialAbilityFull` since the last tick (observe only), while anyone subscribes.
- `Full { get; } -> SpecialAbilityFull` — The notification.

## SpecialAbilityWorld `0.2.56` — Where the game's focus update ran.
enum: Server, Prediction

## SpellAppliedEffect `1.0.0` — An effect a spell's hit puts on, listed apart from the hit's damage (kiln#166: periodic damage and debuffs are reported separately).
- `SpellAppliedEffect(string Id, string DisplayName, DisplayNameSource DisplayNameSource, SpellAppliedEffectKind Kind, PreviewValue Duration, PreviewValue TickInterval, PreviewValue DamagePerTick)`
- `DamagePerTick { get; init; } -> PreviewValue` — For periodic damage, the damage of one tick.
- `DisplayName { get; init; } -> string` — Its name for players, never null or empty.
- `DisplayNameSource { get; init; } -> DisplayNameSource` — Where `DisplayName` comes from.
- `Duration { get; init; } -> PreviewValue` — How long it lasts, in s (the hit's own duration, else the effect's default).
- `Id { get; init; } -> string` — Kiln's id of the effect (`game:buff_<id in hex>`, the buffs registry's).
- `Kind { get; init; } -> SpellAppliedEffectKind` — Periodic damage, a debuff or a buff on the caster.
- `TickInterval { get; init; } -> PreviewValue` — For periodic damage, the time between two ticks, in s.

## SpellAppliedEffectKind `1.0.0` — What kind of effect a spell's hit puts on (kiln#166).
enum: Periodic, Debuff, Buff

## SpellCastEvent `0.2.56` — A spell is released (`SpellEvents.OnCast`): one release event of the spell's sequence fires, before anything is spawned.
- `Aim { get; } -> PlayerAim?` — Where the caster looked at the start of this step (players; null when unknown).
- `Cancel() -> void` — Launches nothing for this release (`SpellCastEvent.Count` 0; with `SpellCastEvent.Refund` its costs of this step are...
- `Caster { get; } -> EntityId` — The actor whose sequence releases the spell: the player, or a creature casting with a spell item.
- `Count { get; set; } -> int` — How many it spawns (0: nothing).
- `Direction { get; set; } -> Vector3?` — The world direction what the release launches flies along (any length; null: the game's aim, toward the crosshair...
- `EventIndex { get; } -> int` — This release among the sequence part's releases of its kind (0-based: the registry's `SpawnEntityEvent#k` /...
- `GameCount { get; } -> int` — How many the game rolled (1 for every spell in the game).
- `IsCanceled { get; } -> bool` — Nothing is launched (the count is 0).
- `IsNpc { get; } -> bool` — True when the caster is a creature (not a player; false when the caster is not known).
- `Kind { get; } -> SpellReleaseKind` — What the release spawns.
- `Program { get; } -> Guid` — The impact program a `SpellReleaseKind.Impact` release starts (empty for the other kinds).
- `Refund { get; set; } -> bool` — When the release is cancelled: true (the default) skips the costs the sequence pays in this same step (mana...
- `SequenceId { get; } -> uint` — The playing sequence: FNV-1a-32 of its ActorSequenceResource GUID (`Abilities.IdOf`).
- `SpawnMode { get; } -> string` — Where an `SpellReleaseKind.Impact` release appears, by the game's own name (`Spawner`, `Cursor`, `Crosshair`...
- `SpeedScale { get; set; } -> float` — The factor of the launch velocity: 1 (the game's speed), 2 twice as fast, 0 dropped where it spawns, below 0...
- `Spell { get; } -> ItemId` — The spell (the sequence's ammunition).
- `SpellName { get; } -> string` — The spell's name (never null).
- `Spread { get; set; } -> float` — Degrees of yaw between extra projectiles (`Combat.OnRelease`'s spread); 0 for impacts, which have none.
- `Staff { get; } -> ItemId` — The staff (the sequence's used item; `ItemId.None` when it has none).
- `StaffName { get; } -> string` — The staff's name (never null; "Nothing" when the sequence has no used item).

## SpellCastHandler `0.2.56` — A handler of `SpellEvents.OnCast`.
- `Invoke(ref SpellCastEvent cast) -> void`

## SpellCastReadyEvent `0.2.56` — A staff spell is charged and about to be released (`SpellEvents.OnCastReady`): its charge time has passed and the staff goes to fire; the spell's sequence then plays...
- `Abort() -> void` — Ends the cast: back to aiming, nothing released or spent (see the remarks).
- `Aim { get; } -> PlayerAim?` — Where the caster looked at the start of this step (null when unknown).
- `Cancel() -> void` — Holds the charge for this step (see the remarks).
- `Caster { get; } -> EntityId` — The player who casts.
- `Charged { get; } -> TimeSpan` — How long the spell has been charging (at least `SpellCastReadyEvent.ChargeTime`; longer while handlers hold it).
- `ChargeTime { get; } -> TimeSpan` — The charge time this cast ran with.
- `IsAborted { get; } -> bool` — A handler ended the cast.
- `IsCanceled { get; } -> bool` — A handler held the charge.
- `IsChanneling { get; } -> bool` — The spell channels.
- `Spell { get; } -> ItemId` — The spell (the staff's ammunition).
- `SpellName { get; } -> string` — The spell's name (never null).
- `Staff { get; } -> ItemId` — The staff.
- `StaffName { get; } -> string` — The staff's name (never null).

## SpellCastReadyHandler `0.2.56` — A handler of `SpellEvents.OnCastReady`.
- `Invoke(ref SpellCastReadyEvent cast) -> void`

## SpellCastStartEvent `0.2.56` — A staff spell begins to charge (`SpellEvents.OnCastStart`): the player holds the button with a spell in the staff and the staff's state machine is about to enter its...
- `Aim { get; } -> PlayerAim?` — Where the caster looked at the start of this step (their camera, as their client sent it; null when no camera has...
- `Cancel() -> void` — Refuses the start for this step (see the remarks).
- `Caster { get; } -> EntityId` — The player who casts.
- `ChargeTime { get; set; } -> TimeSpan` — How long the charge takes: the larger of the staff's and the spell's charge time, after the player's charge speed...
- `FireTime { get; set; } -> TimeSpan` — How long the release takes once charged (the fire phase), set like `SpellCastStartEvent.ChargeTime`.
- `IsCanceled { get; } -> bool` — A handler (this one or one before it) refused the start.
- `IsChanneling { get; } -> bool` — The spell channels (a beam or a channel spell: it goes on while the button is held).
- `IsRepeat { get; } -> bool` — True when this start follows a cast that just fired: the button is still held and the staff charges again for the...
- `Spell { get; } -> ItemId` — The spell: the staff's ammunition (the spell item).
- `SpellName { get; } -> string` — The spell's name as the player's game shows it (never null).
- `Staff { get; } -> ItemId` — The staff the spell is cast with.
- `StaffName { get; } -> string` — The staff's name (never null).

## SpellCastStartHandler `0.2.56` — A handler of `SpellEvents.OnCastStart`.
- `Invoke(ref SpellCastStartEvent cast) -> void`

## SpellCombatPreview `0.2.34` — What `CombatPreview.PreviewSpell` found: the numbers Kiln has mapped, each with its unit, and the others as gaps with their reason; the inputs it took into account...
- `SpellCombatPreview(SpellPreviewStatus Status, string? Reason, EntityId Actor, ulong ContextRevision, ItemInstanceRef Staff, string StaffDisplayName, DisplayNameSource StaffDisplayNameSource, int StaffLevel, int StaffPower, ItemId Spell, string SpellDisplayName, DisplayNameSource SpellDisplayNameSource, int SpellLevel, int SpellPower, IReadOnlyList<SpellDamagePart> HitDamage, PreviewValue BaseHitDamage, PreviewValue CritProbability, PreviewValue CritFactor, PreviewValue CritDamage, PreviewValue ExpectedDamagePerCycle, PreviewValue CastInterval, IReadOnlyList<PreviewEffect> Effects)`
- `Actor { get; init; } -> EntityId` — The caster.
- `Applied { get; init; } -> IReadOnlyList<SpellAppliedEffect>` `1.0.0` — The effects the spell's hit puts on (periodic damage, debuffs, buffs on the caster), listed apart from the hit (a copy).
- `BaseHitDamage { get; init; } -> PreviewValue` — Their sum, damage points per hit, before the caster's attributes, critical hits and the target.
- `CastInterval { get; init; } -> PreviewValue` — The time from one legal cast start to the next.
- `ChargeTime { get; init; } -> PreviewValue` `1.0.0` — How long the cast charges, in s: the larger of the staff's and the spell's charge time, times the caster's...
- `ContextRevision { get; init; } -> ulong` — The context's current revision (also on a refusal: ask again with it).
- `CritDamage { get; init; } -> PreviewValue` — The damage of a critical hit on the neutral target (for a hit with a random factor, at its lowest...
- `CritDamageMax { get; init; } -> PreviewValue` `1.0.0` — The critical hit at the highest random factor; the same as `SpellCombatPreview.CritDamage` for a hit without one.
- `CritFactor { get; init; } -> PreviewValue` — The game's raw critical factor (CritDamageMod): a critical hit adds (factor - 1) times the hit's base damage, so it...
- `CritProbability { get; init; } -> PreviewValue` — The chance of a critical hit (0-1): the sum the game compares its roll against (the caster's critical chance plus...
- `DamagePerSecond { get; init; } -> PreviewValue` `1.0.0` — The damage per second: for a channelled spell while it channels, for another spell...
- `Effects { get; init; } -> IReadOnlyList<PreviewEffect>` — The inputs (a copy).
- `ExpectedDamagePerCycle { get; init; } -> PreviewValue` — The expected damage of one cast on one target: `SpellCombatPreview.HitsPerCast` hits, critical hits weighted by...
- `FireTime { get; init; } -> PreviewValue` `1.0.0` — How long the cast fires, in s: the larger of the staff's and the spell's fire time, times the caster's...
- `Hit { get; init; } -> PreviewValue` `1.0.0` — The damage of one hit without a critical hit on the neutral target, by the game's hit formula: the hit's damage...
- `HitDamage { get; init; } -> IReadOnlyList<SpellDamagePart>` — The hit's damage per kind (a copy).
- `HitMax { get; init; } -> PreviewValue` `1.0.0` — The hit at the highest random factor; the same as `SpellCombatPreview.Hit` for a hit without one.
- `HitsPerCast { get; init; } -> PreviewValue` `1.0.0` — How many direct hits one cast lands on one target: 1 for a projectile, or the explosion it ends in, whose damage...
- `Ok { get; } -> bool` — True for `SpellPreviewStatus.Ok`.
- `Reason { get; init; } -> string?` — Why, for anything but Ok (it starts with the status: `StaleContext: ...`).
- `Spell { get; init; } -> ItemId` — The spell item.
- `SpellDisplayName { get; init; } -> string` — The spell's name for players.
- `SpellDisplayNameSource { get; init; } -> DisplayNameSource` — Where it comes from.
- `SpellLevel { get; init; } -> int` — The spell's level used.
- `SpellPower { get; init; } -> int` — The spell's power at that level.
- `Staff { get; init; } -> ItemInstanceRef` — The staff.
- `StaffDisplayName { get; init; } -> string` — The staff's name for players.
- `StaffDisplayNameSource { get; init; } -> DisplayNameSource` — Where it comes from.
- `StaffLevel { get; init; } -> int` — The staff's level.
- `StaffPower { get; init; } -> int` — The staff's power at that level (the game's formula).
- `Status { get; init; } -> SpellPreviewStatus` — Ok, or why not.

## SpellDamagePart `0.2.34` — The part of a hit of one kind of damage.
- `SpellDamagePart()`
- `SpellDamagePart(GearDamageKind Kind, double Damage)`
- `Damage { get; init; } -> double` — Damage points per hit of that kind.
- `Kind { get; init; } -> GearDamageKind` — The kind (cut to poison).

## SpellEvents `0.2.56` — A staff spell's lifecycle as four cancellable events: `SpellEvents.OnCastStart` (the charge begins), `SpellEvents.OnCastReady` (charged, the release follows)...
- `static IsSpell(ItemId item) -> bool` — True when `item` is in the game's Spell equipment slot: a staff's spell (or a creature's spell ammunition).
- `static OnCast(SpellCastHandler handler, int priority = 0) -> IDisposable` — Runs `handler` for each release of a spell, before anything is spawned (see `SpellCastEvent`).
- `static OnCastReady(SpellCastReadyHandler handler, int priority = 0) -> IDisposable` — Runs `handler` when a staff spell is charged, before it is released (see `SpellCastReadyEvent`).
- `static OnCastStart(SpellCastStartHandler handler, int priority = 0) -> IDisposable` — Runs `handler` when a staff spell begins to charge (see `SpellCastStartEvent`).
- `static OnImpact(SpellImpactHandler handler, int priority = 0, bool eachPart = false) -> IDisposable` — Runs `handler` for each impact of a spell's delivery, before the game applies it (see `SpellImpactEvent`).
- `static Status { get; } -> SpellEventsStatus` — What SpellEvents can do here and what it has done.

## SpellEventsStatus `0.2.56` — What `SpellEvents` can do on this build and what it has done (`SpellEvents.Status`).
- `SpellEventsStatus(bool CastPhases, bool ProjectileReleases, bool ImpactReleases, bool Impacts, bool Refunds, string Detail, ulong Phases, ulong Canceled, ulong ImpactReleaseCount, ulong Faults, ulong Refunded, ulong PaymentsSkipped)`
- `Canceled { get; init; } -> ulong` — Of them refused, held or aborted.
- `CastPhases { get; init; } -> bool` — Start and ready (`SpellEvents.OnCastStart`, `SpellEvents.OnCastReady`): kiln.combat.cast's state machine link resolved.
- `Detail { get; init; } -> string` — Why a part is off ("" when everything is on).
- `Faults { get; init; } -> ulong` — Handler calls that faulted natively (the game's decision stood).
- `ImpactReleaseCount { get; init; } -> ulong` — SpawnImpact releases seen.
- `ImpactReleases { get; init; } -> bool` — Releases of SpawnImpact events (kiln.combat.cast).
- `Impacts { get; init; } -> bool` — Impacts (kiln.abilities' native attachments).
- `PaymentsSkipped { get; init; } -> ulong` — The cost payments those refunds skipped (a cast pays mana and its charge separately).
- `Phases { get; init; } -> ulong` — Start and ready changes the game made while a handler listened.
- `ProjectileReleases { get; init; } -> bool` — Releases of projectiles and entities (`Combat.OnRelease`).
- `Refunded { get; init; } -> ulong` — Cancelled releases whose costs of the step were given back.
- `Refunds { get; init; } -> bool` — A cancelled release's costs can be given back (`SpellCastEvent.Refund`; capability `combat.cast_refund`, its payment...

## SpellImpactEvent `0.2.56` — One impact of a spell (`SpellEvents.OnImpact`): a hit, a heal or a buff on a creature, or the delivery touching the world.
- `Apply() -> SpellImpactOutcome` — Runs the game's effect now (once) and tells what happened; later handlers see it done.
- `AttackCategoryMask { get; } -> uint` — The hit's attack categories (bit n is the game's AttackCategory n; hits only).
- `Buff { get; } -> Guid` — The buff's GUID (buffs only).
- `Cancel() -> void` — Ignores this impact (see the remarks).
- `Caster { get; } -> EntityId` — Who cast it (the delivery's root: the player or the creature).
- `Damage { get; } -> DamageSetup` — The hit's damage setup (per-type factors before the caster's and target's attributes; hits only).
- `Delivery { get; } -> EntityId` — The entity whose program makes the impact: the bolt, the explosion, the beam, the zone.
- `IsCanceled { get; } -> bool` — A handler ignored this impact.
- `IsNpc { get; } -> bool` — True when the caster is not a player.
- `IsRepeat { get; } -> bool` — Another part's impact of a hit already reported on the same creature in this step: only handlers registered with...
- `IsWeakSpot { get; } -> bool` — The delivery touched a weak spot (or another part) of `SpellImpactEvent.Target`: `SpellImpactEvent.Part` is set.
- `Kind { get; } -> SpellImpactKind` — What the impact is.
- `Normal { get; } -> Vector3` — The surface normal or hit direction there (zero when the program passes none).
- `Part { get; } -> EntityId` — The weak spot (or other part) of `SpellImpactEvent.Target` that the delivery touched, when it was one: the entity...
- `Position { get; } -> WorldPosition` — Where it happened (the hit's or the touch's point; a buff: default).
- `ProgramId { get; } -> uint` — That program's id (FNV-1a-32 of its GUID).
- `Spell { get; } -> ItemId` — The spell (`ItemId.None` for a creature's magic hit with no spell item).
- `SpellName { get; } -> string` — The spell's name (never null: "Magic" for a creature's hit with no spell item).
- `Staff { get; } -> ItemId` — The staff (`ItemId.None` when none).
- `StaffName { get; } -> string` — The staff's name (never null; "Nothing" when the delivery has none).
- `Target { get; } -> EntityId` — The creature hit or buffed: for a hit on a weak spot (or another of its parts), the creature it belongs to (the part...

## SpellImpactHandler `0.2.56` — A handler of `SpellEvents.OnImpact`.
- `Invoke(ref SpellImpactEvent impact) -> void`

## SpellImpactKind `0.2.56` — What a spell impact is (`SpellImpactEvent.Kind`).
enum: Hit, Heal, Buff, Landed

## SpellImpactOutcome `0.2.56` — What happened when a spell impact ran (`SpellImpactEvent.Apply`).
- `SpellImpactOutcome()`
- `SpellImpactOutcome(bool Ran, bool Landed, bool Blocked)`
- `Blocked { get; init; } -> bool` — The target blocked the hit (hits only).
- `Landed { get; init; } -> bool` — The game's answer: a hit landed, a buff was given (the program then adds its follow-ups).
- `Ran { get; init; } -> bool` — The game's effect ran (false when a handler cancelled it).

## SpellPreviewStatus `0.2.34` — How a `CombatPreview.PreviewSpell` ended.
enum: Ok, StaleContext, StaleStaff, NotOwned, NotAStaff, NotASpell, NotAPlayer, StaleSpell `1.0.0`

## SpellReleaseKind `0.2.56` — How a spell's release spawns what it delivers (`SpellCastEvent.Kind`).
enum: Projectile, Entity, Impact

## SpellTargetKind `0.2.34` — The target a preview assumes.
enum: Neutral

## SpellTargetProfile `0.2.34` — The target of a preview (only `SpellTargetProfile.Neutral` in this release).
- `SpellTargetProfile(SpellTargetKind Kind)`
- `Kind { get; init; } -> SpellTargetKind` — The kind of target.
- `static Neutral { get; } -> SpellTargetProfile` — One eligible, dry, neutral target (no armour, no susceptibility).

## SummonDespawn `0.2.56` — When Kiln takes a summon away with its caster (`SummonOptions.DespawnWith`, `SummonBlock.DespawnWith`).
enum: Caster, Never

## SummonOptions `0.2.56` — How `Summons.Track` keeps a summon.
- `DespawnWith { get; init; } -> SummonDespawn` — When Kiln takes it away with its caster.
- `Group { get; init; } -> string?` — What it is counted with for its caster (`Summons.Count`, `Summons.MakeRoom`): any name, such as "skeletons".
- `Lifetime { get; init; } -> double?` — Seconds it lives, counted from now (more than 0).

## SummonOverflow `0.2.56` — What a cap does when the caster has as many as it allows (`Summons.MakeRoom`, `SummonBlock.OnMax`).
enum: ReplaceOldest, Refuse

## Summons `0.2.56` — Summons and their casters, on the server: Kiln takes a tracked summon away when its caster dies (the game's dead state) or leaves, when the mod that tracked it...
- `static Count(EntityId owner, string? group = null) -> int` — How many tracked summons `owner` has (in `group`; null: in all).
- `static Despawn(EntityId owner, string? group = null) -> int` — Takes `owner`'s tracked summons (in `group`; null: all) away now; returns how many.
- `static MakeRoom(EntityId owner, string group, int max, int incoming = 1, SummonOverflow onMax = SummonOverflow.ReplaceOldest) -> bool` — A cap of `max` on `owner`'s summons in `group`, before `incoming` new ones: with `SummonOverflow.ReplaceOldest` the...
- `static Of(EntityId owner, string? group = null) -> IReadOnlyList<EntityId>` — `owner`'s tracked summons (in `group`; null: in all), oldest first.
- `static OwnerOf(EntityId summon) -> EntityId` — The caster a tracked summon belongs to, or none.
- `static Release(EntityId summon) -> bool` — Stops tracking `summon` and leaves it in the world.
- `static Track(EntityId summon, EntityId owner, SummonOptions? options = null) -> bool` — Starts tracking `summon` as `owner`'s (its caster).

## TerrainBlast `0.2.56` — A crater for `ExplosionSpec.Terrain`: a terrain blast at the explosion's centre.
- `TerrainBlast(float Radius, TerrainStrength Strength)`
- `Keep { get; init; } -> bool` — As `TerrainDamageOptions.Keep`.
- `Radius { get; init; } -> float` — The crater's radius in metres (0.25 to `Explosions.MaxRadius`).
- `RespectKilnZones { get; init; } -> bool` — As `TerrainDamageOptions.RespectKilnZones`.
- `Strength { get; init; } -> TerrainStrength` — How hard it hits each hardness of material (`TerrainStrength.Tnt` ...); not all 0 (a crater with no damage digs...

## TerrainDamageOptions `0.2.56` — Options of `Terrain.Damage` (Kiln.Terrain).
- `AllowLargeRadius { get; init; } -> bool` — Lets the radius go past `Explosions.MaxRadius` up to `Explosions.LargeRadiusLimit`.
- `Edit { get; init; } -> TerrainEdit` — What the blast does.
- `Keep { get; init; } -> bool` — Keep the crater over restarts (`Build.Keep` over the sphere's box).
- `LoadTimeout { get; init; } -> TimeSpan` — How long to wait for the ground under the sphere to load before giving up (`TerrainRefusal.NotLoaded`).
- `Owner { get; init; } -> EntityId` — Who the blast is for.
- `RespectKilnZones { get; init; } -> bool` — Kiln's protection zones that deny terraforming refuse the blast when they reach into its sphere (true, the default...

## TerrainDamageResult `0.2.56` — What a terrain blast did.
- `TerrainDamageResult(bool Ran, TerrainRefusal Refusal)`
- `Confirmed { get; init; } -> bool` — True when Kiln saw the game's answer (the terraforming call of the blast's impact).
- `Impact { get; init; } -> EntityId` — The blast's impact entity (it removes itself after two seconds); none when nothing was spawned.
- `Ran { get; init; } -> bool` — The game's terraforming ran on the sphere.
- `Reason { get; init; } -> string` — What happened, in plain words, never null.
- `Refusal { get; init; } -> TerrainRefusal` — Why it did not, or `TerrainRefusal.None`.
- `ZoneId { get; init; } -> uint` — The zone that refused it (`TerrainRefusal.KilnZone`), else 0.

## TerrainEdit `0.2.56` — What a terrain blast does to the ground (the game's terraforming kinds).
enum: Remove, Flatten, FlattenHorizontal, OvergrowthAdd, OvergrowthRemove, DecayAdd, DecayRemove

## TerrainRefusal `0.2.56` — Why an explosion or a terrain blast did not happen, or did only in part.
enum: None, KilnZone, GamePermission, NotLoaded, Budget, Failed, Unsupported `0.2.61`

## TerrainRefusals `0.2.61` — Names of `TerrainRefusal` for players (since 0.2.0-dev.33.3).
- `static DisplayName(this TerrainRefusal refusal) -> string` — The refusal's name for players, in English, never null or empty ("Kiln zone", "Not supported").

## TerrainStrength `0.2.56` — How hard a terrain blast hits each hardness of material: the damage it deals to one cell of that hardness (the game's `DamageTerraformingSetup`).
- `TerrainStrength()`
- `TerrainStrength(int Soft, int SlightlyHard, int ModeratelyHard, int Hard, int VeryHard)`
- `static readonly Barrel -> TerrainStrength` — An explosive barrel: 6000, 5500, 5000, 4500, 100.
- `Hard { get; init; } -> int` — Damage to hard material.
- `IsValid { get; } -> bool` — True when every damage is 0 or more.
- `static readonly Meteor -> TerrainStrength` — A meteor (and an explosive arrow): 3000, 2500, 2000, 1500, 100.
- `static readonly Mine -> TerrainStrength` — A scavenger mine: 4000, 3500, 3000, 2500, 100.
- `ModeratelyHard { get; init; } -> int` — Damage to moderately hard material (rough stone).
- `Scaled(double factor) -> TerrainStrength` — The same strength with every damage multiplied by `factor` (rounded half away from zero, at least 0).
- `SlightlyHard { get; init; } -> int` — Damage to slightly hard material (rough wood).
- `Soft { get; init; } -> int` — Damage to soft material (dirt, sand, snow).
- `static readonly SoftOnly -> TerrainStrength` — Soft ground only (a creature's small blast): 200, 100, 0, 0, 0.
- `static readonly Tnt -> TerrainStrength` — A first-tier bomb (TNT T1): 3000, 2500, 2000, 1500, 25.
- `static readonly TntT3 -> TerrainStrength` — A third-tier bomb (TNT T3): 3000, 2500, 2000, 1500, 50.
- `static readonly TntT4 -> TerrainStrength` — A fourth-tier bomb (TNT T4): 3000, 2500, 2000, 1500, 75.
- `VeryHard { get; init; } -> int` — Damage to very hard material (granite, iron, gold).

## TriggerTargetNames `1.0.0` — Display names for `TriggerTargets`.
- `static DisplayName(this TriggerTargets targets) -> string` — The target filter's name for players, in English, never null or empty.

## TriggerTargets `1.0.0` — Which targets a hit or kill trigger runs on (since 1.0).
enum: All, Creatures, Objects
