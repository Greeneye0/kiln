# Hooks (Kiln.Hooks)

## BytePattern — Byte patterns in the common "48 8B ??
- `static Parse(string pattern) -> short[]` — Parses `pattern` into one entry per byte: 0-255 for a byte, -1 for a wildcard.

## Constants — sigdb layout constants for mods.
- `static Get(string name) -> long` — The sigdb constant `name` (core, or "\<modid>/name").
- `static TryGet(string name, out long value) -> bool` — Looks up the sigdb constant `name` like `Constants.Get` but returns false instead of throwing when it is unresolved...

## DetourHandler — A detour handler: returns the value the hooked function should yield.
- `Invoke(HookCall call) -> nuint`

## GameFunctionCall `0.2.64` — An active entry hook call passed to a `GameFunctionHandler`.
- `ArgF32(int pos) -> float` — Reads the 32-bit floating-point argument at position `pos` (0..19).
- `ArgF64(int pos) -> double` — Reads the 64-bit floating-point argument at position `pos` (0..19).
- `ArgInt(int pos) -> long` — Reads the 64-bit integer or pointer argument at position `pos` (0..19).
- `Caller { get; } -> nuint` — Return address of the native caller, or 0 if unknown.
- `CallOriginal() -> void` — Invokes the underlying original function (or active test fake) at most once during an `GameFunctionPhase.Override`...
- `Cancel() -> void` — Marks this call cancelled (honoured during `GameFunctionPhase.Before` when the function permits...
- `Cancelled { get; } -> bool` — True if a `GameFunctionPhase.Before` handler cancelled the call.
- `FunctionId { get; } -> uint` — Stable numeric id of the game function being called.
- `OriginalCalled { get; } -> bool` — True once `GameFunctionCall.CallOriginal` has invoked the underlying function.
- `Overridden { get; } -> bool` — True if an `GameFunctionPhase.Override` handler is active on this call.
- `RetF32() -> float` — Reads the 32-bit floating-point return register (low 4 bytes of `xmm0`).
- `RetF64() -> double` — Reads the 64-bit floating-point return register (low 8 bytes of `xmm0`).
- `RetInt() -> long` — Reads the integer or pointer return register (`rax`).
- `SetArgF32(int pos, float v) -> void` — Writes the 32-bit floating-point argument at position `pos` (0..19).
- `SetArgF64(int pos, double v) -> void` — Writes the 64-bit floating-point argument at position `pos` (0..19).
- `SetArgInt(int pos, long v) -> void` — Writes the 64-bit integer or pointer argument at position `pos` (0..19).
- `SetRetF32(float v) -> void` — Writes the 32-bit floating-point return register (low 4 bytes of `xmm0`).
- `SetRetF64(double v) -> void` — Writes the 64-bit floating-point return register (low 8 bytes of `xmm0`).
- `SetRetInt(long v) -> void` — Writes the integer or pointer return register (`rax`).
- `Unwinding { get; } -> bool` — True in an `GameFunctionPhase.After` handler while the call is unwinding (the original or an override threw or...

## GameFunctionConflict `0.2.64` — An active override conflict reported by `kiln.gate.functions`.
- `GameFunctionConflict(string FunctionId, string DisplayName, string Symbol, string Kind, string Winner, string WinnerLabel, IReadOnlyList<string> Losers)`
- `DisplayName { get; init; } -> string` — Human-readable function name, never null or empty.
- `FunctionId { get; init; } -> string` — Canonical function id with competing overrides.
- `Kind { get; init; } -> string` — Conflict kind (for example `"override"`).
- `Losers { get; init; } -> IReadOnlyList<string>` — Owners of earlier overrides superseded by `Winner`.
- `Symbol { get; init; } -> string` — Backing sigdb symbol name.
- `Winner { get; init; } -> string` — Owner of the effective (latest) override.
- `WinnerLabel { get; init; } -> string` — Diagnostic label of the winning override.

## GameFunctionDescriptor `0.2.64` — Immutable descriptor of a cataloged game function, carried by generated bindings or manual callers.
- `GameFunctionDescriptor(string id, uint stableId, string symbol, GameFunctionSide side, GameFunctionThread thread, GameFunctionStability stability, GameFunctionModes modes, string capability = "", string? displayName = null)` — Creates a descriptor for a cataloged game function.
- `Capability { get; } -> string` — Capability row gating this function, or empty when ungated.
- `DisplayName { get; } -> string` — Human-readable display name, never null or empty.
- `Id { get; } -> string` — Canonical Kiln function identifier.
- `Modes { get; } -> GameFunctionModes` — Allowed entry hook and call modes.
- `Side { get; } -> GameFunctionSide` — Process side on which this function exists.
- `Stability { get; } -> GameFunctionStability` — Informational stability tier (the 1.0 promise covers only `GameFunctionStability.Advanced`).
- `StableId { get; } -> uint` — Permanent numeric id from `ids.lock.json`.
- `Symbol { get; } -> string` — Backing sigdb symbol name.
- `Thread { get; } -> GameFunctionThread` — Expected execution thread.

## GameFunctionHandler `0.2.64` — Entry hook handler invoked by `GameFunctions`.
- `Invoke(ref GameFunctionCall call) -> void`

## GameFunctionInfo `0.2.64` — Runtime metadata for a built-in or community game function.
- `GameFunctionInfo(string Id, uint StableId, string Symbol, string DisplayName, string Capability, GameFunctionSide Side, GameFunctionThread Thread, GameFunctionStability Stability, GameFunctionModes Modes, int TapCount, GameFunctionState State, int SubscriberCount, int OverrideCount, int ConflictCount, bool Resolved)`
- `Capability { get; init; } -> string` — Capability row gating this function, or empty if ungated.
- `ConflictCount { get; init; } -> int` — Recorded override conflict count.
- `DisplayName { get; init; } -> string` — Human-readable name, never null or empty.
- `Id { get; init; } -> string` — Canonical Kiln function identifier (for example `"combat.applyDamage"`).
- `Modes { get; init; } -> GameFunctionModes` — Allowed entry hook and call modes.
- `OverrideCount { get; init; } -> int` — Active override subscribers.
- `Resolved { get; init; } -> bool` — True when the function resolved on this build.
- `Side { get; init; } -> GameFunctionSide` — Process side on which the function exists.
- `Stability { get; init; } -> GameFunctionStability` — Informational stability tier (the 1.0 promise covers only `Advanced`).
- `StableId { get; init; } -> uint` — Permanent ID from `ids.lock.json` for a built-in function.
- `State { get; init; } -> GameFunctionState` — Current runtime state.
- `SubscriberCount { get; init; } -> int` — Active hook registrations.
- `Symbol { get; init; } -> string` — Backing symbol for a built-in function.
- `TapCount { get; init; } -> int` — Number of declared mid-function taps.
- `Thread { get; init; } -> GameFunctionThread` — Expected execution thread.

## GameFunctionModes `0.2.64` — Allowed entry hook and direct-call modes on a cataloged game function.
enum: None, Call, Observe, Before, After, Cancel, Override

## GameFunctionNamedCall `1.0.0` — One named call of the game: the call a listed function makes to another listed function at one place, listed so a native mod can wrap just that call (`wrap_call`).
- `Available { get; } -> bool` — True when a wrapper could be placed on it now.
- `CalleeId { get; } -> string` — Canonical id of the function the call goes to; a wrapper has that function's signature.
- `DisplayName { get; } -> string` — Human-readable name, never null or empty.
- `FunctionId { get; } -> string` — Canonical id of the function the call is in.
- `Name { get; } -> string` — The name to wrap it by: the function the call is in, `#`, the call's name.
- `Reason { get; } -> string` — Why it is not available; empty when it is.
- `Symbol { get; } -> string` — The call's place as the signature database names it (it ends in `Call`), the same `symbol` a native mod reads; never...
- `WrapperCount { get; } -> int` — Wrappers on it now.

## GameFunctionNamedCallWrapper `1.0.0` — One native wrapper on a named call.
- `Label { get; } -> string` — Its label.
- `NewestFirst { get; } -> bool` — It runs before the others of its priority.
- `Owner { get; } -> string` — The mod or service that placed it.
- `Priority { get; } -> int` — Its priority in the call's chain (a higher one runs first).

## GameFunctionPhase `0.2.64` — Entry hook subscription phase on a cataloged game function.
enum: Observe, Before, After, Override

## GameFunctions `0.2.64` — Managed interface to Kiln's canonical `gameFunctions` registry (`kiln.gate.functions` v1): inspect cataloged game functions and override conflicts, and subscribe to...
- `static After(GameFunctionDescriptor descriptor, GameFunctionHandler handler, int priority = 0) -> HookResult` — Subscribes an `GameFunctionPhase.After` handler using `descriptor`.
- `static After(GameFunctionDescriptor descriptor, GameFunctionHandler handler, int priority, Action onDisabled) -> HookResult` — Like `GameFunctions.After`, with `onDisabled` run if Kiln switches the subscription off after a fault.
- `static After(string id, GameFunctionHandler handler, int priority = 0) -> HookResult` — Subscribes an `GameFunctionPhase.After` handler to `id`.
- `static After(string id, GameFunctionHandler handler, int priority, Action onDisabled) -> HookResult` — Like `GameFunctions.After`, with `onDisabled` run if Kiln switches the subscription off after a fault.
- `static All() -> IReadOnlyList<GameFunctionInfo>` — Returns metadata and live status for every cataloged game function.
- `static Available { get; } -> bool` — True when the native `kiln.gate.functions` v1 service is loaded on this build or at least one community library game...
- `static Before(GameFunctionDescriptor descriptor, GameFunctionHandler handler, int priority = 0) -> HookResult` — Subscribes a `GameFunctionPhase.Before` handler using `descriptor`.
- `static Before(GameFunctionDescriptor descriptor, GameFunctionHandler handler, int priority, Action onDisabled) -> HookResult` — Like `GameFunctions.Before`, with `onDisabled` run if Kiln switches the subscription off after a fault.
- `static Before(string id, GameFunctionHandler handler, int priority = 0) -> HookResult` — Subscribes a `GameFunctionPhase.Before` handler to `id`.
- `static Before(string id, GameFunctionHandler handler, int priority, Action onDisabled) -> HookResult` — Like `GameFunctions.Before`, with `onDisabled` run if Kiln switches the subscription off after a fault.
- `static Conflicts() -> IReadOnlyList<GameFunctionConflict>` — Returns all active override conflicts currently reported by `kiln.gate.functions` and published community library...
- `static Find(string id) -> GameFunctionInfo?` — Looks up a cataloged game function by its canonical id.
- `static FindBySymbol(string symbol) -> GameFunctionInfo?` — Looks up a cataloged game function by its backing sigdb symbol name.
- `static FindNamedCall(string name) -> GameFunctionNamedCall?` `1.0.0` — Looks up a named call, such as `"world.playerSystem#jumpLearned"`.
- `static FindTap(string id, string tapName) -> GameFunctionTapInfo?` — Looks up a declared mid-function tap by parent function id and tap name.
- `static IsResolved(GameFunctionDescriptor descriptor) -> bool` — True when `descriptor`'s function resolved on this game build (or is hooked): one lock-free read, cheap enough to...
- `static IsResolved(string id) -> bool` — True when the function `id` resolved on this game build (or is hooked).
- `static NamedCalls(string id) -> IReadOnlyList<GameFunctionNamedCall>` `1.0.0` — The named calls inside a cataloged function, in catalog order.
- `static NamedCallWrappers(string name) -> IReadOnlyList<GameFunctionNamedCallWrapper>` `1.0.0` — Who wraps a named call, in the order they run.
- `static Observe(GameFunctionDescriptor descriptor, GameFunctionHandler handler, int priority = 0) -> HookResult` — Subscribes a read-only `GameFunctionPhase.Observe` handler using `descriptor`.
- `static Observe(GameFunctionDescriptor descriptor, GameFunctionHandler handler, int priority, Action onDisabled) -> HookResult` — Like `GameFunctions.Observe`, with `onDisabled` run if Kiln switches the subscription off after a fault.
- `static Observe(string id, GameFunctionHandler handler, int priority = 0) -> HookResult` — Subscribes a read-only `GameFunctionPhase.Observe` handler to `id`.
- `static Observe(string id, GameFunctionHandler handler, int priority, Action onDisabled) -> HookResult` — Like `GameFunctions.Observe`, with `onDisabled` run if Kiln switches the subscription off after a fault.
- `static Override(GameFunctionDescriptor descriptor, GameFunctionHandler handler, int priority = 0) -> HookResult` — Subscribes an `GameFunctionPhase.Override` handler using `descriptor`.
- `static Override(GameFunctionDescriptor descriptor, GameFunctionHandler handler, int priority, Action onDisabled) -> HookResult` — Like `GameFunctions.Override`, with `onDisabled` run if Kiln switches the subscription off after a fault.
- `static Override(string id, GameFunctionHandler handler, int priority = 0) -> HookResult` — Subscribes an `GameFunctionPhase.Override` handler to `id`.
- `static Override(string id, GameFunctionHandler handler, int priority, Action onDisabled) -> HookResult` — Like `GameFunctions.Override`, with `onDisabled` run if Kiln switches the subscription off after a fault.
- `static TapModify(GameFunctionDescriptor descriptor, string tapName, GameFunctionTapHandler handler, int priority = 0) -> HookResult` — Subscribes a writable `GameFunctionTapMode.Modify` handler to a mid-function tap using `descriptor`.
- `static TapModify(GameFunctionDescriptor descriptor, string tapName, GameFunctionTapHandler handler, int priority, Action onDisabled) -> HookResult` — Like `GameFunctions.TapModify`, with `onDisabled` run if Kiln switches the subscription off after a fault.
- `static TapModify(string id, string tapName, GameFunctionTapHandler handler, int priority = 0) -> HookResult` — Subscribes a writable `GameFunctionTapMode.Modify` handler to a mid-function tap.
- `static TapModify(string id, string tapName, GameFunctionTapHandler handler, int priority, Action onDisabled) -> HookResult` — Like `GameFunctions.TapModify`, with `onDisabled` run if Kiln switches the subscription off after a fault.
- `static TapObserve(GameFunctionDescriptor descriptor, string tapName, GameFunctionTapHandler handler, int priority = 0) -> HookResult` — Subscribes a read-only `GameFunctionTapMode.Observe` handler to a mid-function tap using `descriptor`.
- `static TapObserve(GameFunctionDescriptor descriptor, string tapName, GameFunctionTapHandler handler, int priority, Action onDisabled) -> HookResult` — Like `GameFunctions.TapObserve`, with `onDisabled` run if Kiln switches the subscription off after a fault.
- `static TapObserve(string id, string tapName, GameFunctionTapHandler handler, int priority = 0) -> HookResult` — Subscribes a read-only `GameFunctionTapMode.Observe` handler to a mid-function tap.
- `static TapObserve(string id, string tapName, GameFunctionTapHandler handler, int priority, Action onDisabled) -> HookResult` — Like `GameFunctions.TapObserve`, with `onDisabled` run if Kiln switches the subscription off after a fault.

## GameFunctions.Items `0.2.64` — Advanced game-function descriptors in the `items` area.
- `static readonly AttrFind -> GameFunctionDescriptor` — Attribute Find (items.attrFind).
- `static readonly EquipItem -> GameFunctionDescriptor` — Equip Item (items.equipItem).
- `static readonly GetItemVolume -> GameFunctionDescriptor` — Get Item Volume (items.getItemVolume).

## GameFunctions.Rules `0.2.64` — Advanced game-function descriptors in the `rules` area.
- `static readonly QuatRotate -> GameFunctionDescriptor` — Quaternion Rotate Vector (rules.quatRotate).

## GameFunctions.Weather `0.2.64` — Advanced game-function descriptors in the `weather` area.
- `static readonly SampleAt -> GameFunctionDescriptor` — Weather Sample At (weather.sampleAt).

## GameFunctions.World `0.2.64` — Advanced game-function descriptors in the `world` area.
- `static readonly GetComponent -> GameFunctionDescriptor` — Get Component (world.getComponent).
- `static readonly GetEntityTransform -> GameFunctionDescriptor` — Get Entity Transform (world.getEntityTransform).
- `static readonly GetTemplateComponent -> GameFunctionDescriptor` — Get Template Component (world.getTemplateComponent).

## GameFunctionSide `0.2.64` — Process side on which a cataloged game function exists.
enum: Server, Client, Both

## GameFunctionStability `0.2.64` — Informational stability tier of a cataloged game function.
enum: Internal, Service, Advanced

## GameFunctionState `0.2.64` — Runtime resolution and hook state of a cataloged game function or tap.
enum: Unresolved, Resolved, Hooked, Faulted, Unavailable

## GameFunctionTapHandler `0.2.64` — Mid-function tap handler invoked by `GameFunctions`.
- `Invoke(ref Registers regs, nuint caller) -> void`

## GameFunctionTapInfo `0.2.64` — Runtime metadata and status of one mid-function register tap.
- `GameFunctionTapInfo(uint FunctionId, int TapIndex, string Name, string Symbol, string Capability, GameFunctionTapMode Mode, bool Checked, GameFunctionState State, int SubscriberCount, ulong ReadMask, ulong WriteMask, bool Resolved)`
- `Capability { get; init; } -> string` — Effective capability row gating this tap.
- `Checked { get; init; } -> bool` — True when checked hook installation is required.
- `DisplayName { get; } -> string` — The tap's readable name, made from `GameFunctionTapInfo.Name` (`"damageFinal"` reads "Damage Final"); never null or...
- `FunctionId { get; init; } -> uint` — Stable id of the parent game function.
- `Mode { get; init; } -> GameFunctionTapMode` — Maximum mode allowed by this tap.
- `Name { get; init; } -> string` — Tap name within the parent function.
- `ReadMask { get; init; } -> ulong` — Bitmask of registers declared readable at this tap.
- `Resolved { get; init; } -> bool` — True when the tap resolved on this build.
- `State { get; init; } -> GameFunctionState` — Current runtime state.
- `SubscriberCount { get; init; } -> int` — Active subscribers on this tap.
- `Symbol { get; init; } -> string` — Backing sigdb symbol name.
- `TapIndex { get; init; } -> int` — Zero-based index of this tap within its parent function.
- `WriteMask { get; init; } -> ulong` — Bitmask of registers declared writable at this tap.

## GameFunctionTapMode `0.2.64` — Subscription mode for a mid-function register tap.
enum: Observe, Modify

## GameFunctionThread `0.2.64` — Expected execution thread of a cataloged game function.
enum: Any, ServerTick, ClientMain, Render, JobWorker

## HookCall — A detour call in progress.
- `ArgCount { get; } -> int` — Number of valid argument slots (4 on x64).
- `CallOriginal() -> nuint` — Runs the rest of the detour chain and then the real function, with the current argument values, and returns what it...
- `ReadArgAs<T>(int i) -> T` — Reinterprets argument `i` as an unmanaged value (e.g. a pointer dereferenced by the caller).
- `this[int i] { get; set; } -> nuint` — Argument `i` (0..3): rcx, rdx, r8, r9.

## HookHandle — A handle to an installed hook or patch; removing it is idempotent.
- `Dispose() -> void` — Removes the hook or patch, like `HookHandle.Remove`.
- `Reason { get; } -> string?` `0.2.4` — The late installation refusal, or null.
- `Remove() -> void` — Removes this hook/patch.
- `State { get; } -> HookRegistrationState` `0.2.4` — Pending until the next safe tick; Installed, Refused, or Removed afterwards.

## HookModule `0.2.11` — A loaded module opened for hooks with `Hooks.Module`: another mod's DLL or a loader's DLL (Creative Mode's `creative.dll`, say).
- `At(nuint offset) -> nuint` — The absolute address of the code at `offset` from the module's base (an RVA, as a disassembler shows it for the DLL).
- `Base { get; } -> nuint` — Where the module is loaded.
- `CodeEnd { get; } -> nuint` — The end of its last executable section (absolute, exclusive).
- `CodeStart { get; } -> nuint` — The start of its first executable section (absolute).
- `Contains(nuint address) -> bool` — Whether `address` lies in the module's code span.
- `Describe(nuint address) -> string` — "creative.dll+0x15F5F7" for an address in the module.
- `Find(string pattern) -> nuint` — The single address in the module's code matching `pattern` (sigdb syntax: hex bytes, `??` wildcards, holes act as...
- `FindAll(string pattern, int max = 64) -> nuint[]` — Up to `max` addresses in the module's code matching `pattern`, in address order.
- `IsGame { get; } -> bool` — True for the game's exe (Kiln hooked its code already; nothing was pinned).
- `Name { get; } -> string` — The name it was opened by (its file name, as given to `Hooks.Module`).
- `Size { get; } -> nuint` — Its image size in bytes.

## HookRefusedEvent `0.2.4` — A typed hook was refused (`HookResult.Ok` false, or later on a pending request's handle): a game update changed the function, its symbol no longer resolves, or...
- `ModId { get; } -> string` — The mod that asked for the hook.
- `Reason { get; } -> string` — Why it was refused (the same text as `HookResult.Reason`).
- `Symbol { get; } -> string` — The sigdb symbol it was asked for.

## HookRegistrationState `0.2.4` — The lifecycle of a hook request.
enum: Pending, Installed, Refused, Removed

## HookResult `0.2.4` — The outcome of installing a typed hook.
- `HookResult(bool Ok, string? Reason, HookHandle? Handle)`
- `Handle { get; init; } -> HookHandle?` — Removes the hook (it also goes when the mod unloads); null when refused.
- `Ok { get; init; } -> bool` — True when installed or accepted pending; inspect Pending and Handle.State for completion.
- `Pending { get; } -> bool` — The request was accepted and will install at the next safe tick.
- `Reason { get; init; } -> string?` — Why it was refused; null when `Ok`.

## Hooks — Forge's lowest tier for Kiln: install inline detours (with a callable original and a priority chain, like a Mixin @Inject head/tail with cancellation) and...
- `static Available { get; } -> bool` — True when kiln.hooks is loaded on this build.
- `static Detour(nuint address, DetourHandler handler, int priority = 0) -> HookHandle` — Detours the function at `address` (absolute).
- `static Detour(string symbol, DetourHandler handler, int priority = 0) -> HookHandle` — Detours the function at `symbol` (a sigdb name - core, or "\<modid>/name" from a shipped fragment).
- `static FindInModule(string moduleName, string pattern) -> nuint` `0.2.11` — The single address matching `pattern` in the code of the loaded module `moduleName`, which this opens for hooks...
- `static Mid(nuint address, MidHandler handler, int priority = 0) -> HookHandle` — Installs a mid-function hook at `address` (absolute).
- `static Mid(string symbol, MidHandler handler, int priority = 0) -> HookHandle` — Installs a mid-function hook at `symbol`.
- `static Module(string name) -> HookModule` `0.2.11` — Opens the loaded module `name` (its file name: `"creative.dll"`) for hooks: another mod's DLL or a loader's DLL.
- `static Stats() -> HooksStats` — Hook/patch counts for diagnostics.
- `static TryModule(string name, out HookModule? module) -> bool` `0.2.11` — `Hooks.Module` that returns false when no module of that name is loaded (yet).

## HooksStats — Snapshot of what kiln.hooks has installed.
- `HooksStats()`
- `HooksStats(int DetourTargets, int MidTargets, int Handlers, int Patches, ulong DetourCalls, ulong MidCalls)`
- `DetourCalls { get; init; } -> ulong` — Detour dispatches since the game started.
- `DetourTargets { get; init; } -> int` — Distinct addresses that have at least one detour handler.
- `Handlers { get; init; } -> int` — Live handlers of every kind across all chains.
- `MidCalls { get; init; } -> ulong` — Mid-hook dispatches since the game started, counted the same way as `DetourCalls`.
- `MidTargets { get; init; } -> int` — Distinct addresses that have at least one mid-hook handler.
- `Patches { get; init; } -> int` — Live byte patches (`Memory.Patch`).

## Keep — Zeroed native memory that outlives a mod's reload: the same block for the same key for the life of the process (the first call with a key decides the size).
- `static Block(string key, int size) -> nint` — The block for `key` of `size` bytes, zeroed on first use.
- `static Span<T>(string key, int count) -> Span<T>` — The block as a span of `T` (its first-use size, in whole T).

## LibraryGameAdapter `0.2.64` — Author-friendly high-level C# adapters that connect a provider's checked Kiln typed game operation (`TypedHooks` / `SigDescriptor` or a manually adapted checked game...
- `static Attach<TRequest, TReply>(ModLibraries libraries, LibraryGameFunction<TRequest, TReply> key, SigDescriptor descriptor, int priority = 0, TReply declinedReturn = default(TReply)) -> LibraryGameAttachResult<TRequest, TReply>` — Attaches a mod-owned, named, checked `SigDescriptor` (from the provider's shipped sigdb fragment) to a declared...
- `static Create<TRequest, TReply>(ModLibraries libraries, LibraryGameFunction<TRequest, TReply> key, Func<TRequest, LibraryAnswer<TReply>>? directOriginal = null) -> LibraryGameBridge<TRequest, TReply>` — Creates a checked callback bridge for a provider-owned `LibraryGameFunction` whose engine-originated callback is...

## `LibraryGameAdapter<TRequest, TReply>` `0.2.64` — Live adapter linking a mod-owned checked `SigDescriptor` (`TypedHooks`) to a `LibraryGameSource`.
- `Dispatch(LibraryWorld world, TRequest request) -> LibraryResult<TReply>` — Dispatches an owner-initiated call through the shared `LibraryGameSource` chain.
- `Dispose() -> void` — Closes this adapter and removes its underlying typed hook.
- `HookReason { get; } -> string?` — Refusal reason if a pending checked typed hook installation was refused at a later safe tick.
- `HookState { get; } -> HookRegistrationState` — Current installation state of the underlying checked typed hook.
- `Id { get; } -> string` — Provider-qualified community library member ID (for example `"orchard:api.harvest"`).
- `Reason { get; } -> string` — Human-readable explanation of `LibraryGameAdapter.Status`.
- `Role { get; } -> LibraryRole` — Declared execution role for this game function (`LibraryRole.Authority` or `LibraryRole.Client`).
- `Status { get; } -> LibraryStatus` — Current availability of this adapter and its underlying `LibraryGameSource`.
- `Symbol { get; } -> string` — Mod-owned sigdb symbol backing this adapter (for example `"orchard/Harvest"`).

## `LibraryGameAttachResult<TRequest, TReply>` `0.2.64` — Outcome of attaching a checked `SigDescriptor` to a `LibraryGameFunction`.
- `LibraryGameAttachResult(bool Ok, string? Reason, LibraryGameAdapter<TRequest, TReply>? Adapter)`
- `Adapter { get; init; } -> LibraryGameAdapter<TRequest, TReply>?` — Live adapter handle when `Ok` is true; otherwise null.
- `Ok { get; init; } -> bool` — True when attached (or accepted pending installation at the next safe tick).
- `Pending { get; } -> bool` — True while the underlying checked typed hook is pending installation at the next safe tick.
- `Reason { get; init; } -> string?` — Refusal explanation when `Ok` is false; otherwise null.

## `LibraryGameBridge<TRequest, TReply>` `0.2.64` — Checked callback bridge connecting a manually adapted or synthetic provider-owned game callback to a `LibraryGameSource`.
- `Dispatch(LibraryWorld world, TRequest request) -> LibraryResult<TReply>` — Dispatches an owner-initiated call through the shared `LibraryGameSource` chain.
- `DispatchFromGame(TRequest request, Func<TRequest, LibraryAnswer<TReply>> invokeOriginal) -> LibraryGameOutcome<TReply>` — Routes a game-originated invocation through the shared `LibraryGameSource` chain once, invoking `invokeOriginal` at...
- `Dispose() -> void` — Closes this bridge and releases its callback references.
- `Id { get; } -> string` — Provider-qualified community library member ID.
- `Reason { get; } -> string` — Human-readable explanation of `LibraryGameBridge.Status`.
- `Role { get; } -> LibraryRole` — Declared execution role for this game function.
- `Status { get; } -> LibraryStatus` — Current availability of the underlying `LibraryGameSource`.

## LibraryGameDisposition `0.2.64` — High-level outcome of dispatching a game-originated invocation through a `LibraryGameSource`.
enum: Ignored, Granted, Declined

## `LibraryGameOutcome<TReply>` `0.2.64` — Outcome of routing a game-originated invocation through `LibraryGameBridge`.
- `Declined { get; } -> bool` — True when `LibraryGameOutcome.Disposition` is `LibraryGameDisposition.Declined`.
- `Disposition { get; } -> LibraryGameDisposition` — Whether the library dispatch granted a value, declined the call, or ignored/did not apply.
- `Granted { get; } -> bool` — True when `LibraryGameOutcome.Disposition` is `LibraryGameDisposition.Granted`.
- `Ignored { get; } -> bool` — True when `LibraryGameOutcome.Disposition` is `LibraryGameDisposition.Ignored`.
- `OriginalAnswer { get; } -> LibraryAnswer<TReply>` — Validated answer returned by the underlying game original if it ran; default otherwise.
- `OriginalInvoked { get; } -> bool` — True when the underlying game original ran once during this invocation.
- `Passthrough { get; } -> bool` — True when this invocation was a direct-call passthrough on the same thread (already inside the adapter's dispatch...
- `Result { get; } -> LibraryResult<TReply>` — Full underlying library dispatch result (or a synthesized success/refusal for a passthrough).
- `Status { get; } -> LibraryStatus` — Stable status code of `LibraryGameOutcome.Result`.
- `TryGetOriginalValue(out TReply value) -> bool` — Reads the accepted reply produced by the underlying game original when it already ran once.
- `TryGetValue(out TReply value) -> bool` — Reads the granted reply when `LibraryGameOutcome.Granted` is true.
- `Value { get; } -> TReply` — The validated reply when `LibraryGameOutcome.Granted` is true; throws otherwise.

## Memory — Reads and writes the game process's memory, and applies byte patches (access transformers) that are restored automatically when the mod unloads.
- `static Patch(nuint address, params byte[] bytes) -> HookHandle` — Overwrites bytes at `address`, remembering the originals; restored when the handle is removed or the mod unloads.
- `static PatchGroup(params PatchPlace[] places) -> PatchGroup` `1.0.0` — Makes a patch group: several places switched together, all or none.
- `static Read<T>(nuint address) -> T` — Reads `T` from `address`.
- `static ReadBytes(nuint address, int count) -> byte[]` — Copies `count` bytes from `address`.
- `static TryRead<T>(nuint address, out T value) -> bool` — Reads `T` from `address` like `Memory.Read` but returns false instead of throwing when the memory is unreadable.
- `static Write<T>(nuint address, T value) -> void` — Writes `T` to `address`, as the mod's raw entry of the Gate.

## MidHandler — A mid-hook handler: reads and writes the registers in place.
- `Invoke(ref Registers regs) -> void`

## OriginalCode — Finds and reads the running executable's code as it is in the exe file, before any hook.
- `static Available { get; } -> bool` — True when the exe file could be read and parsed.
- `static FindUnique(string pattern) -> nuint` — The single address whose original bytes match `pattern` ("48 8B ??
- `static Read(nuint address, int count) -> byte[]` — The bytes at `address` as they are in the exe file.
- `static TryFindUnique(string pattern, out nuint address, out string why) -> bool` — Like `OriginalCode.FindUnique`, without throwing; `why` says "no match", "N+ matches", or why the pattern or...

## PatchGroup `1.0.0` — Several code patches switched together: every place gets its new bytes, or none does.
- `Dispose() -> void` — Ends the group, like `PatchGroup.Remove`.
- `Remove() -> void` — Ends the group and frees its places.
- `Set(bool on) -> PatchGroupState` — Switches the group on or off and returns where it stands: `PatchGroupState.On` or `PatchGroupState.Off` when it was...
- `State { get; } -> PatchGroupState` — Where the group stands now.

## PatchGroupState `1.0.0` — Where a `PatchGroup` stands.
enum: Removed, Off, On, WaitingOn, WaitingOff

## PatchPlace `1.0.0` — One place of a `PatchGroup`: the bytes an address holds while the group is on.
- `PatchPlace(nuint address, byte[] bytes, byte[]? expected = null)` — A place at `address` that holds `bytes` while the group is on; off, it holds what was there when the group was made.
- `Address { get; } -> nuint` — Where the bytes go.
- `Bytes { get; } -> ReadOnlyMemory<byte>` — The bytes the place holds while the group is on.
- `Expected { get; } -> ReadOnlyMemory<byte>?` — The bytes that must be there when the group is made, or null when the group takes what it finds.

## PeCode — The .text section of a PE32+ file as it is mapped at `loadedBase`: its bytes, with the image's DIR64 base relocations applied for the difference between the preferred...
- `FindUnique(ReadOnlySpan<short> pattern, out int count) -> long` — The RVA of the single match of `pattern` (see `BytePattern`), or -1.
- `static Parse(ReadOnlySpan<byte> file, ulong loadedBase) -> PeCode` — Parses an x64 PE32+ image.
- `static Parse(ReadOnlySpan<byte> file, ulong loadedBase, ReadOnlySpan<byte> mappedHeaders) -> PeCode` — Like `PeCode.Parse`, requiring all mapped PE headers to match the file before using its bytes.
- `Text { get; } -> byte[]` — The .text section's bytes, with the image's base relocations applied for the base it is loaded at.
- `TextRva { get; } -> uint` — The RVA (offset from the image base) of the start of the .text section.
- `TryRead(ulong rva, Span<byte> dst) -> bool` — The bytes at `rva` (relative to the image base); false outside .text.

## Registers — Full CPU register context at a mid hook.
- `R10 -> nuint` — General registers.
- `R11 -> nuint` — General registers.
- `R12 -> nuint` — General registers.
- `R13 -> nuint` — General registers.
- `R14 -> nuint` — General registers.
- `R15 -> nuint` — General registers.
- `R8 -> nuint` — General registers.
- `R9 -> nuint` — General registers.
- `Rax -> nuint` — General registers.
- `Rbp -> nuint` — General registers.
- `Rbx -> nuint` — General registers.
- `Rcx -> nuint` — General registers.
- `Rdi -> nuint` — General registers.
- `Rdx -> nuint` — General registers.
- `Rflags -> nuint` — General registers.
- `Rip -> nuint` — Where execution goes on (the next hook, or the overwritten instructions).
- `Rsi -> nuint` — General registers.
- `Rsp -> nuint` — General registers.
- `TrampolineRsp -> nuint` — safetyhook's rule: starts at `Rsp - 8` (it points at `Registers.Rip`); the game resumes with `rsp = TrampolineRsp; ret`.
- `Xmm(int n) -> Span<byte>` — xmm register `n` (0..15) as a 16-byte span.
- `XmmD(int n) -> double` — The low 8 bytes of xmm`n` as a double (a float argument/return).
- `XmmF(int n) -> float` — The low 4 bytes of xmm`n` (0..15) as a float (a float argument/return).

## SigArg `0.2.4` — One declared parameter of a descriptor.
- `SigArg()`
- `SigArg(string Name, SigKind Kind, uint Size)`
- `Kind { get; init; } -> SigKind` — The parameter's type.
- `Name { get; init; } -> string` — The parameter's name in the descriptor.
- `Size { get; init; } -> uint` — The size in bytes.

## SigCall `0.2.4` — A typed call in flight, as the generated `Call` wraps it.
- `CallOriginal() -> void` — Runs the rest of the hook chain and the game's function once, with the arguments as they are now, and stores its result.
- `F32(int p) -> float` — A float position (the low 4 bytes of its xmm register or stack slot).
- `F64(int p) -> double` — A double position.
- `Int(int p) -> ulong` — The 8-byte integer slot of position `p` (upper bytes of a narrow type are garbage).
- `OriginalCalled { get; } -> bool` — Whether `SigCall.CallOriginal` ran.
- `RetAddress { get; } -> void*` — The address of rax (a struct of 1/2/4/8 bytes returned by value lives in it).
- `RetF32 { get; } -> float` — The float return (the low 4 bytes of xmm0).
- `RetF64 { get; } -> double` — The double return.
- `RetInt { get; } -> ulong` — The integer / pointer return (rax).
- `ReturnBuffer { get; } -> void*` — The caller's return buffer (sret: position 0), valid during the call.
- `SetF32(int p, float value) -> void` — Writes a float position.
- `SetF64(int p, double value) -> void` — Writes a double position.
- `SetInt(int p, ulong value) -> void` — Writes the 8-byte integer slot of position `p`.
- `SetRetF32(float value) -> void` — Sets the float return.
- `SetRetF64(double value) -> void` — Sets the double return.
- `SetRetInt(ulong value) -> void` — Sets rax.
- `Skip() -> void` — Ends the call without the game's function: the result is what the handler set (zero otherwise; an sret buffer as the...
- `SlotAddress(int p) -> void*` — The address of position `p`'s integer slot (a by-value struct of 1/2/4/8 bytes lives in it).

## SigDescriptor `0.2.4` — A typed descriptor as the generated class carries it: the declared parameters (never the hidden return buffer), the return, `sret` and `invoke`.
- `SigDescriptor(string symbol, SigKind ret, uint retSize, bool sret, SigInvoke invoke, params SigArg[] args)` — A descriptor of `symbol`.
- `Args { get; } -> IReadOnlyList<SigArg>` — The declared parameters, in order.
- `Invoke { get; } -> SigInvoke` — Whether a direct call is offered.
- `Positions { get; } -> int` — Call positions: the declared parameters plus the hidden buffer.
- `Ret { get; } -> SigKind` — The return kind.
- `RetSize { get; } -> uint` — The return's size in bytes (a struct's; 0 for void).
- `Sret { get; } -> bool` — The function returns a struct through a hidden first pointer.
- `StackCount { get; } -> int` — Positions on the stack (beyond the fourth).
- `Symbol { get; } -> string` — The sigdb symbol.

## SigFrame `0.2.4` — A call frame for a typed direct call (the generated `Invoke`): the four integer and four float registers and up to 16 stack positions, then rax and xmm0 for the result.
- `RetF32 { get; } -> float` — The low 4 bytes of xmm0 after the call.
- `RetF64 { get; } -> double` — The low 8 bytes of xmm0 after the call.
- `RetInt { get; } -> ulong` — rax after the call.
- `SetF32(int p, float value) -> void` — Sets float position `p`.
- `SetF64(int p, double value) -> void` — Sets double position `p`.
- `SetInt(int p, ulong value) -> void` — Sets integer position `p`.

## SigHandler `0.2.4` — A handler as the generated `Detour` installs it.
- `Invoke(SigCall call) -> void`

## SigInvoke `0.2.4` — Whether a descriptor offers a direct call (sigdb `"invoke"`).
enum: None, Tick, Any

## SigKind `0.2.4` — The type of an argument or return of a typed descriptor (KILN_SIG_* in kiln_hooks.h).
enum: Void, S8, U8, S16, U16, S32, U32, S64, U64, F32, F64, Bool, Ptr, ByVal, Struct

## SigSummary — Result of resolving a mod's shipped symbol fragment.
- `SigSummary()`
- `SigSummary(int Symbols, int SymbolsOk, int Constants, int ConstantsOk, int Features, int FeaturesOk)`
- `Constants { get; init; } -> int` — How many constants the fragment declares.
- `ConstantsOk { get; init; } -> int` — How many of those constants resolved on this build.
- `Features { get; init; } -> int` — How many features the fragment declares.
- `FeaturesOk { get; init; } -> int` — How many of those features are on for this build.
- `Symbols { get; init; } -> int` — How many symbols the fragment declares.
- `SymbolsOk { get; init; } -> int` — How many of those symbols resolved on this build.

## Symbols — sigdb symbol lookup and image scanning for mods: core symbols, the mod's own shipped fragment, and ad-hoc pattern scans in the running executable.
- `static Find(string pattern) -> nuint` — The single address matching `pattern` (sigdb syntax; holes act as wildcards).
- `static FindAll(string pattern, int max = 64) -> nuint[]` — Up to `max` addresses matching `pattern`.
- `static Get(string name) -> nuint` — Absolute address of the sigdb symbol `name` (a core name, or "\<modid>/name" from the mod's shipped fragment).
- `static Hole(string pattern, nuint match, string hole) -> long` — Value of a named hole in `pattern` matched at `match` (a rel32 hole gives the absolute target).
- `static ImageBase { get; } -> nuint` — The image base of the running executable.
- `static ImageSize { get; } -> nuint` — The image size in bytes.
- `static LoadShipped() -> SigSummary` — Loads the calling mod's shipped symbol fragment (`<modDir>/sigdb/<side>.json`) against the running exe.
- `static TryGet(string name, out nuint address) -> bool` — Looks up the sigdb symbol `name` like `Symbols.Get` but returns false instead of throwing when it is unresolved on...

## TypedHooks `0.2.4` — What the generated classes call: install a typed hook, call a described function.
- `static Detour(SigDescriptor sig, SigHandler handler, int priority = 0) -> HookResult` — Installs a typed hook on `sig`'s symbol.
- `static Invoke(SigDescriptor sig, ref SigFrame frame) -> void` — Calls `sig`'s function with `frame` (through its hook chain, as the game's own callers do) and leaves the result in it.
