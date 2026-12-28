# Api (Kiln.Api): part 4 of 4

## ModChangelogEntry `0.2.50` — One version's notes from the mod's `kiln.mod.json "changelog"`.
- `ModChangelogEntry(string Version, string? Date, IReadOnlyList<string> Notes)`
- `Date { get; init; } -> string?` — The release day as written (`yyyy-MM-dd`); null when the entry has none.
- `Notes { get; init; } -> IReadOnlyList<string>` — The notes as written, in order; plain text, one bullet each.
- `Version { get; init; } -> string` — The version, normalized (`1.2` is `1.2.0`).

## `ModConfig<T>` — A mod's typed config.
- `Value { get; } -> T` — The running values.

## ModContext — Everything a mod gets from Kiln.
- `DataDirectory { get; } -> string` — Per-mod persistent directory (`kiln/data/<id>`), created on first use: since 0.2.0-dev.33.35 the first read of this...
- `EmfLua { get; } -> EmfLua` `0.2.64` — Publish versioned functions and hooks to local scripts in Kiln's bundled EMF Lua host.
- `Files { get; } -> ModFiles` `0.2.47` — Read-only mod-relative files, for folder and package installs alike.
- `GameLog { get; } -> GameLogEvents` — Lines of the game's own log, delivered on the tick thread.
- `Info { get; } -> ModInfo` — The mod's identity and metadata (its `kiln.mod.json`).
- `Libraries { get; } -> ModLibraries` `0.2.64` — Typed contracts with other mods in this process.
- `Locale { get; } -> ModLocale` — The mod's strings from `locales/<language>.json` (see `Mod.Text`).
- `Log { get; } -> Logger` — The mod's logger: lines go to `kiln.log` tagged with the mod's id.
- `Messages { get; } -> ModMessages` — Inter-mod messages sent to this mod with `Mods.Send` (Forge's InterModComms).
- `Scheduler { get; } -> Scheduler` — Run work on the tick thread from anywhere; await the next tick.
- `Tasks { get; } -> KilnTasks` `0.2.10` — Run heavy work off the tick, on Kiln's own worker threads, attributed to this mod (`KilnTasks`).
- `Tick { get; } -> TickEvents` — Server-world tick events (up to 60 a second; about 24.5 on an empty dedicated server).

## ModDependency — A dependency declared in `kiln.mod.json`.
- `ModDependency(string Id, string VersionRange, bool Optional)`
- `Id { get; init; } -> string` — The mod id depended on (`kiln` means Kiln itself).
- `Optional { get; init; } -> bool` — Load after it when present; load anyway when absent.
- `VersionRange { get; init; } -> string` — Accepted versions, e.g. `^1.2`, `>=1.0 <2`, `[1.0,2.0)`; `*` = any.

## ModDisabledEvent — The fault policy disabled a mod (too many exceptions within the window; kiln.json `mods.fault_limit`, `mods.fault_window_s`).
- `CrashReport { get; } -> string?` — Path of the crash report, when one was written.
- `Faults { get; } -> int` — The exceptions the mod threw since it was loaded.
- `Id { get; } -> string` — The disabled mod's id.
- `Reason { get; } -> string` — The last exception's message.

## ModEntry — One mod Kiln knows about (loaded or not).
- `Dependencies { get; } -> IReadOnlyList<ModDependency>` — The dependencies the mod declared, in manifest order.
- `Directory { get; } -> string` — The installed folder or `.kiln` filename; use `ModContext.Files` to read its content.
- `Error { get; } -> string?` — Why the mod is not loaded (or was disabled); null otherwise.
- `Id { get; } -> string` — The mod's id.
- `Info { get; } -> ModInfo?` — The full manifest metadata, when the manifest could be read.
- `IsLoaded { get; } -> bool` — True when `ModEntry.State` is `ModState.Loaded`.
- `LoadIndex { get; } -> int` — Position in the load order (0 = first), -1 when not loaded.
- `Name { get; } -> string` — The mod's display name.
- `Side { get; } -> ModSide` — Where the mod runs.
- `State { get; } -> ModState` — What became of the mod.
- `Stats { get; } -> ModStats` — Live stats (tick time, faults) of the running instance; zero when not loaded.
- `Version { get; } -> string` — The mod's version.

## ModFiles `0.2.47` — A mod's read-only content, whether installed as a folder or a `.kiln` package.
- `DisplayName { get; } -> string` — A never-null name for this mod's content, suitable for diagnostics.
- `Enumerate(string directory = "") -> IReadOnlyList<string>` — Lists files recursively beneath a relative directory (empty means the mod root).
- `Exists(string path) -> bool` — Whether a file exists (not a directory).
- `Open(string path) -> Stream` — Opens a readable, non-writable stream.
- `ReadAllBytes(string path) -> byte[]` — Reads a file into a new byte array.

## ModInfo — Identity and metadata of a loaded mod, from its `kiln.mod.json`.
- `ModInfo(string Id, string Name, string Version, string Directory)`
- `Advanced { get; init; } -> bool` — Legacy manifest metadata.
- `ApiVersion { get; init; } -> string` — The Kiln API range the mod declared (`apiVersion`).
- `Authors { get; init; } -> IReadOnlyList<string>` — The mod's authors from `kiln.mod.json`.
- `Changelog { get; init; } -> IReadOnlyList<ModChangelogEntry>` `0.2.50` — The mod's notes per version from its `kiln.mod.json "changelog"`, newest first; empty when it has none or none Kiln...
- `Dependencies { get; init; } -> IReadOnlyList<ModDependency>` — Declared dependencies (required and optional), in manifest order.
- `Description { get; init; } -> string` — The mod's description from `kiln.mod.json`; empty when it has none.
- `Directory { get; init; } -> string` — The installed folder or `.kiln` filename.
- `Exports { get; init; } -> IReadOnlyList<string>` — Assemblies (file names) that dependent mods compile against and share at run time.
- `Features { get; init; } -> IReadOnlyList<string>` — Kiln features the mod requires (`Game.HasFeature`).
- `Icon { get; init; } -> string?` `1.0.0` — The full path of the icon the mod's `kiln.mod.json` names (`"icon"`, a PNG in the mod folder: 256 x 256 px, sRGB...
- `Id { get; init; } -> string` — Unique id (`[a-z0-9][a-z0-9._-]*`, at most 64 characters).
- `License { get; init; } -> string?` — The license the manifest names; null when it names none.
- `Name { get; init; } -> string` — Display name.
- `Side { get; init; } -> ModSide` — Where the mod runs: `server` (default), `client` or `both`.
- `SteamMessages { get; init; } -> bool` `0.2.13` — The mod talks to Steam users directly: its kiln.mod.json says `"steamMessages": true`, so it may open its own Steam...
- `Url { get; init; } -> string?` — The web address the manifest names; null when it names none.
- `Version { get; init; } -> string` — The mod's version (semantic versioning).

## ModLibraries `0.2.64` — Publish or use another mod's C# API in this process.
- `After<TRequest, TReply>(LibraryGameFunction<TRequest, TReply> key, Action<TRequest, TReply> handler, int priority = 0) -> LibrarySubscription` — Register an after-hook on an imported `gameFunction`.
- `Before<TRequest, TReply>(LibraryGameFunction<TRequest, TReply> key, Func<TRequest, LibraryGameChange<TRequest, TReply>> handler, int priority = 0) -> LibrarySubscription` — Register a before-hook on an imported `gameFunction`.
- `Bind<TRequest, TReply>(LibraryCall<TRequest, TReply> key) -> LibraryBinding<TRequest, TReply>` — Bind a declared import to its resolved provider generation.
- `Bind<TRequest, TReply>(LibraryGameFunction<TRequest, TReply> key) -> LibraryBinding<TRequest, TReply>` — Bind a declared `gameFunction` import to its resolved provider generation for direct calls.
- `Caller { get; } -> string?` — Immediate invoker of this handler, if any.
- `Define<T, TValue>(LibraryModifier<T, TValue> key) -> LibraryModifierSource<T, TValue>` — Define a modifier chain owned by this provider during setup.
- `Define<T>(LibraryDecision<T> key) -> LibraryDecisionSource<T>` — Define a decision owned by this provider during setup.
- `Define<T>(LibraryNotice<T> key) -> LibraryNoticeSource<T>` — Define a notice during setup and keep the publishing handle with its provider.
- `Define<TRequest, TReply>(LibraryGameFunction<TRequest, TReply> key, Func<TRequest, LibraryAnswer<TReply>> original) -> LibraryGameSource<TRequest, TReply>` — Define a library-owned game function during setup and register its original implementation.
- `Observe<T>(LibraryObservation<T> key, Action<T> observer, int priority = 0) -> LibrarySubscription` — Request a read-only observation during setup.
- `Observe<TRequest, TReply>(LibraryGameFunction<TRequest, TReply> key, Action<TRequest, TReply> handler, int priority = 0) -> LibrarySubscription` — Register a final read-only observation hook on an imported `gameFunction`.
- `Origin { get; } -> string?` — Initial owner of the current action, if any.
- `Override<TRequest, TReply>(LibraryGameFunction<TRequest, TReply> key, Func<TRequest, LibraryOriginal<TRequest, TReply>, LibraryAnswer<TReply>> handler, int priority = 0) -> LibrarySubscription` — Register an override hook on an imported `gameFunction`.
- `Post(LibraryWorld world, Action<LibraryWorld> action) -> LibraryStatus` — Queue a synchronous action for the next local tick.
- `Provide<TRequest, TReply>(LibraryCall<TRequest, TReply> key, Func<TRequest, LibraryAnswer<TReply>> handler) -> void` — Register the implementation of a declared call during setup.
- `Provide<TRequest, TReply>(LibraryCall<TRequest, TReply> key, Func<TRequest, LibraryAnswer<TReply>> handler, LibrarySubscription source) -> void` — Register a query whose availability follows the exact observation declared in the package.
- `ProvideFromNumber<TRequest, TReply>(LibraryCall<TRequest, TReply> key, Func<TRequest, int, LibraryAnswer<TReply>> handler) -> void` — Provide an authority query using the applied integer declared for this member.
- `Subscribe<T, TValue>(LibraryModifier<T, TValue> key, Func<T, TValue, TValue, LibraryChange<TValue>> modifier, PointOrder? order = null) -> LibrarySubscription` — The callback receives the immutable subject, original value and current value, in that order.
- `Subscribe<T>(LibraryDecision<T> key, Func<T, LibraryVote> vote, PointOrder? order = null) -> LibrarySubscription` — Register an ordered voter during setup.
- `Subscribe<T>(LibraryNotice<T> key, Action<T> observer, PointOrder? order = null) -> LibrarySubscription` — Listen for a declared provider's facts.
- `World { get; } -> LibraryWorld` — Capture a token for this owner and current role.

## ModLoader `1.0.0` — Which mod loader runs a mod Kiln knows about.
enum: Unknown, Kiln, Native, Plugin, Emf, Eml, ShroudForge, Set, Greeneye, Flame, Shroudtopia, Enshwick, ShroudLink, Ember, DllMod

## ModLocale — A mod's strings in the languages it ships: one JSON file per language in `locales/` beside `kiln.mod.json` (`en.json`, `de.json`, `pt-BR.json`).
- `Directory { get; } -> string` — The `locales` folder (it need not exist).
- `const Fallback = "en" -> string` — The language every other falls back to.
- `Get(string key, params object?[] args) -> string` — The text of `key` in the language of the game (`Game.Language`), with its placeholders filled.
- `GetIn(string language, string key, params object?[] args) -> string` — Like `ModLocale.Get` for another language, e.g. one a player chose in your own settings.
- `Has(string key) -> bool` — Some file in the game language's lookup order has `key`.
- `Keys { get; } -> IReadOnlyList<string>` — Every key any file has, sorted.
- `Languages { get; } -> IReadOnlyList<string>` — The languages that have a file, as lower-case tags ("de", "pt-br"), sorted.
- `static LookupOrder(string language) -> IReadOnlyList<string>` — The language tags tried for `language`, in order: the language itself, its closest relatives, its main variety, English.
- `const MaxFileBytes = 1048576 -> int` — A locale file larger than this is not read (logged): texts, not data.
- `Missing(string language) -> IReadOnlyList<string>` — The keys the English file has that `language` has no text for in its own files: its file and its main variety's...
- `static Normalize(string? language) -> string` — "pt_BR", "PT-br" and " pt-br " are all "pt-br".
- `Reload() -> void` — Reads the files again.
- `TryGet(string key, out string text) -> bool` — The text of `key` in the language of the game, placeholders as written.

## ModMessages — A mod's inbox for `Mods.Send`.
- `Dropped { get; } -> long` — Messages dropped because the inbox was full.
- `On(string method, Action<ImcMessage> handler) -> IDisposable` — Handles messages for `method`; dispose the result to stop.
- `Queued { get; } -> int` — Messages waiting for a handler.
- `Take(string method) -> IReadOnlyList<ImcMessage>` — Takes (removes and returns) queued messages for `method` that no handler took, for mods that prefer to poll (Forge's...

## ModOperationResult — Result of a mod operation requested through `Mods`.
- `ModOperationResult(bool Ok, string Message, IReadOnlyList<string> Affected)`
- `Affected { get; init; } -> IReadOnlyList<string>` — Every mod id the operation unloaded or loaded (a reload cascades to dependents).
- `Message { get; init; } -> string` — What happened, for logs and chat.
- `Ok { get; init; } -> bool` — Whether the operation fully succeeded.

## ModReloadedEvent — A mod was hot-reloaded (control command `reload`, `Mods.ReloadAsync`).
- `Cascade { get; } -> IReadOnlyList<string>` — Dependents that were unloaded and loaded again with it, in load order.
- `Id { get; } -> string` — The reloaded mod's id.
- `Ok { get; } -> bool` — False when the mod or one of its dependents failed to load again.
- `Version { get; } -> string` — The version now on disk (it may have changed).

## Mods — The mod list, per-mod state and inter-mod messages.
- `static All { get; } -> IReadOnlyList<ModEntry>` — Every mod Kiln found, in load order (loaded first), then the ones that did not load.
- `const ApiVersion = "1.0.0" -> string` — The Kiln mod API version this Kiln implements; a manifest's `apiVersion` is checked against it.
- `static BootState(string modId) -> BootModReport` `0.2.3` — A mod's part in this process's boot generation (Mod.OnBoot, chapter 08): its state, its committed definitions...
- `static Current { get; } -> ModEntry?` — The mod whose code is running on this thread (null outside mod code).
- `static FindKnown(string id, ModLoader? loader = null) -> KnownModInfo?` `1.0.0` — Finds a mod Kiln sees across any loader (or restricted to `loader`).
- `static Get(string id) -> ModEntry?` — The mod with `id`, loaded or not; null when Kiln never saw it.
- `static IsEnabled(string id, ModLoader? loader = null) -> bool` `1.0.0` — True when a mod with `id` (optionally for `loader`) is installed and switched on for this process.
- `static IsInstalled(string id, ModLoader? loader = null) -> bool` `1.0.0` — True when a mod with `id` (optionally for `loader`) is installed on disk, whether switched on or off.
- `static IsLoaded(string id) -> bool` — True when the mod with this id is loaded.
- `static Known { get; } -> IReadOnlyList<KnownModInfo>` `1.0.0` — Every mod Kiln sees across every loader (Kiln, native, plugins, EMF, EML, ShroudForge, SET, Greeneye, Flame...
- `static Load(string folder, Action<ModOperationResult> done) -> void` — Callback forms for code without a synchronization context (services, chat commands): the operation runs at the start...
- `static LoadAsync(string folder) -> Task<ModOperationResult>` — Loads a mod folder or `.kiln` filename beneath `kiln/mods/` at the start of the next step.
- `static Reload(string id, Action<ModOperationResult> done) -> void` — Callback forms for code without a synchronization context (services, chat commands): the operation runs at the start...
- `static ReloadAsync(string id) -> Task<ModOperationResult>` — Reloads a mod from disk at the start of the next step, together with every mod that depends on it (dependents unload...
- `static RuntimeApiVersion { get; } -> string` — The Kiln mod API version of the Kiln that is running (for example `0.2.37`); a manifest's `apiVersion` is checked...
- `static Send(string targetId, string method, object? payload = null) -> bool` — Sends an inter-mod message (Forge's `InterModComms.sendTo`).
- `static Side { get; } -> ModSide` — The side this process runs as (from the core: dedicated server or client).
- `static SkippedStarts { get; } -> IReadOnlyList<SkippedStart>` `1.0.0` — The mods Kiln skips on this side because the game crashed in their start, or because their start was cut off twice...
- `static TryAgain(string kind, string id) -> bool` `1.0.0` — "Try again" for one of `Mods.SkippedStarts`: takes it off the list, so it starts at the next start.
- `static Unload(string id, Action<ModOperationResult> done) -> void` — Callback forms for code without a synchronization context (services, chat commands): the operation runs at the start...
- `static UnloadAsync(string id) -> Task<ModOperationResult>` — Unloads a mod (and its dependents) at the start of the next step.
- `static VersionOf(string id, ModLoader? loader = null) -> string?` `1.0.0` — The declared version of `id` (optionally for `loader`), or null when the mod is not known or declares no version.

## ModSide — Where a mod runs.
enum: Server, Client, Both

## ModsLoadedEvent — All mods found at start-up are loaded (Forge's `FMLLoadCompleteEvent`).
- `Loaded { get; } -> IReadOnlyList<ModEntry>` — Loaded mods in load order.
- `NotLoaded { get; } -> IReadOnlyList<ModEntry>` — Mods that failed or were skipped, with `ModEntry.Error`.

## ModState — What happened to a mod Kiln found in `kiln/mods`.
enum: Pending, Loaded, Disabled, Failed, Skipped, Unloaded

## ModStats — Time and faults of one mod since it was loaded.
- `ModStats()`
- `ModStats(long Steps, double TotalMs, double PreMsPerStep, double PostMsPerStep, double MaxMs, int Faults, int RecentFaults, DateTime? LastFault, string? LastFaultMessage)`
- `Faults { get; init; } -> int` — The exceptions it has thrown since it was loaded.
- `LastFault { get; init; } -> DateTime?` — When the last fault happened (UTC); null when there was none.
- `LastFaultMessage { get; init; } -> string?` — The exception type, its message and where it was thrown, for the last fault; null when there was none.
- `MaxMs { get; init; } -> double` — The longest single run of its handlers, in milliseconds.
- `PostMsPerStep { get; init; } -> double` — The average time its Post handlers took per step, in milliseconds.
- `PreMsPerStep { get; init; } -> double` — The average time its Pre handlers took per step, in milliseconds.
- `RecentFaults { get; init; } -> int` — The faults inside the fault policy's time window (`mods.fault_window_s`); the mod is disabled when this reaches...
- `Steps { get; init; } -> long` — The steps the mod's Pre handlers have run in since it was loaded.
- `TotalMs { get; init; } -> double` — The time spent in its handlers, Pre and Post together, in milliseconds.

## NamedCodeInfo `1.0.0` — One piece of code registered by name (a creature brain, a target or attack picker, a rule condition or action, a sense filter, a map action or a map offer provider, a...
- `DisplayName { get; init; } -> string` — Whose and which, for a player or an admin: "\<holder>: \<name>", the holder being the mod's name (its id when the...
- `Mine { get; init; } -> bool` — The mod whose code reads registered it (the same mod load; a mod loaded again starts without the old load's entries).
- `Mod { get; init; } -> string?` — The id of the loaded mod it is filed under; null when no mod's code registered it (Kiln itself).
- `Name { get; init; } -> string` — The name as Kiln keeps it, and as data files, rules and calls name it: the name given (a sense filter a mod...

## OverrideInfo — One claim in force (`Overrides.Active`).
- `OverrideInfo(string Mod, string Target, string Detail)`
- `Detail { get; init; } -> string` — For a resource field: its path and value.
- `Mod { get; init; } -> string` — The mod that holds it ("kiln" for Kiln's own tools).
- `Target { get; init; } -> string` — What it holds: the name given to `Overrides.Claim`, or a resource.

## OverrideResult — The answer to a claim.
- `OverrideResult(OverrideStatus Status, string Message, string? HeldBy = null)`
- `HeldBy { get; init; } -> string?` — For `OverrideStatus.Conflict`: the id of the mod that holds the thing.
- `Message { get; init; } -> string` — A sentence for the log or the player.
- `Ok { get; } -> bool` — True when `OverrideResult.Status` is `OverrideStatus.Applied`.
- `Status { get; init; } -> OverrideStatus` — What happened.

## Overrides — Changes a mod makes to shared things, each with a way back.
- `static Active { get; } -> IReadOnlyList<OverrideInfo>` — Every claim in force, by every mod, oldest first.
- `static Claim(string target, Action apply, Action restore) -> OverrideResult` — Claims `target` (any name that is the same for everyone who wants that thing, such as `"mymod:max-players"` or...
- `static HolderOf(string target) -> string?` — The id of the mod that holds `target` (a `Overrides.Claim` name), or null.
- `static Release(string target) -> bool` — Gives back this mod's claim on `target` (runs its restore).
- `static RestoreAll() -> int` — Gives back every claim this mod holds, newest first: resource fields get what the game had, and each...

## OverrideStatus — What happened to a claim.
enum: Applied, Conflict, NotFound, Unavailable

## Pacing — Where the engine waits and how many worker threads it starts.
- `static Available { get; } -> bool` — At least one wait or cap can be used on this build: Kiln found the place in the game's code.
- `static CapTaskWorkers(TaskWorkerCaps caps) -> bool` — Caps the worker threads each task group starts with, for the calling mod.
- `static EffectiveTaskWorkerCaps { get; } -> TaskWorkerCaps` — The cap each task group starts with, as the mods asked for them (0: left to the game).
- `static HandlerCount(PacingSites site) -> int` — Handlers registered now, per site (diagnostics).
- `static OnLoopWait(LoopWaitHandler handler) -> PacingHandler` — Runs `handler` before every wait of the engine's event loop on its handles, on the thread that waits: the main loop...
- `static OnServerWait(ServerWaitHandler handler) -> PacingHandler` — Runs `handler` where the server's game loop has picked its wait between two passes (`Pacing.ServerIdleWaitNs`...
- `const ServerIdleWaitNs = 40000000 -> long` — The server loop's wait with nobody online (nanoseconds).
- `const ServerMaxWaitNs = 1000000000 -> long` — The longest wait a handler can set for the server loop: what handlers leave is clamped into `Pacing.ServerMinWaitNs`...
- `const ServerMinWaitNs = 100000 -> long` — The shortest wait a handler can set for the server loop: the game's own shortest (`Pacing.ServerSlowWaitNs`).
- `const ServerOnlineWaitNs = 1000000 -> long` — The server loop's wait with players online.
- `const ServerSlowWaitNs = 100000 -> long` — The server loop's wait after a pass longer than 14 ms.
- `static Sites { get; } -> PacingSites` — Which waits this build lets mods pace (what the game's code lets Kiln hook).
- `static TaskWorkersStarted { get; } -> bool` — The task system has started its worker pools: caps come too late.

## PacingHandler — A pacing handler a mod registered.
- `Dispose() -> void` — Removes the handler.
- `Faulted { get; } -> bool` — The handler threw too often and was removed (see `Pacing`).
- `Found { get; } -> bool` — This build has the wait the handler is for (it will be called).

## PacingSites — Which of the game's waits this build lets mods pace.
enum: None, LoopWait, MessageWait, ServerWait, TaskWorkers

## PersonalAttribute `0.2.56` — The author's hint that an entry (or a whole section or config class) is the player's own choice, such as something that only changes what that player sees.
- `PersonalAttribute(string? why = null)`
- `ServerReads { get; set; } -> bool` `0.2.74` — The server this player joins may read the entry (`ConfigFile.PlayerValue`): the player's game sends its value there...
- `Why { get; } -> string` — The reason as given, trimmed; "" when there is none.

## PickupReevaluationResult `0.2.4` — What `Decisions.ReevaluatePickup` did.
- `PickupReevaluationResult(bool Ok, string? Reason, int ExposuresReset)`
- `ExposuresReset { get; init; } -> int` — How many exposures were reopened.
- `Ok { get; init; } -> bool` — True when at least one exposure was reopened.
- `Reason { get; init; } -> string?` — `NoActiveExposure` when the pair had none (no pickup was held for it, or the receiver left the item's range, or its...

## PlayerRef — A person on this server: the Steam id, the character they play (may be empty) and their session entity (none while offline).
- `PlayerRef()`
- `PlayerRef(ulong SteamId, Guid CharacterId, EntityRef Entity)`
- `CharacterId { get; init; } -> Guid` — The game's CharacterId; `Guid.Empty` when unknown.
- `Entity { get; init; } -> EntityRef` — The session entity while in game; `EntityRef.None` while offline.
- `HasCharacter { get; } -> bool` — True when the character is known.
- `IsNone { get; } -> bool` — True when every part is empty.
- `IsOnline { get; } -> bool` — True only when the held session entity has a serial and is still alive (`EntityRef.IsAlive`).
- `IsSamePerson(PlayerRef other) -> bool` — Compares Steam ids when both are non-zero; otherwise compares character ids when both are non-empty; otherwise false.
- `static readonly None -> PlayerRef` — No player.
- `static Of(EntityId player) -> PlayerRef` — The player whose session entity this is; `PlayerRef.None` when it is not a player in game.
- `Resolve() -> PlayerRef` — The same person, with their current session entity (`EntityRef.None` when offline).
- `SteamId { get; init; } -> ulong` — SteamID64; 0 when unknown.

## PlayerSettingChangedEvent `0.2.74` — Server: what a player has for an entry marked `[Personal(ServerReads = true)]` changed (`ConfigFile.PlayerValue` answers something new): their game's values arrived...
- `Config { get; } -> ConfigFile` — The config that holds the entry.
- `ModId { get; } -> string` — The id of the mod that owns `PlayerSettingChangedEvent.Config`.
- `Path { get; } -> string` — The entry's dotted key path ("flight.camera").
- `Player { get; } -> EntityId` — The player's entity in the server world.
- `Source { get; } -> PlayerSettingSource` — Where `PlayerSettingChangedEvent.Value` came from.
- `Value { get; } -> object?` — The value now, of the entry's own type.

## PlayerSettingSource `0.2.74` — Where the value `ConfigFile.PlayerValue` answers came from.
enum: Default, Player, Locked

## `Point<TIn, TOut>` — A point a mod defined: it asks it with `Point.Decide` whenever its rule applies.
- `AllowRefuse { get; } -> bool` — Whether a link may refuse: a `PointVerdict.Refuse` then ends the chain with `PointOutcome.Refused`.
- `Decide(TIn input, TOut answer) -> PointDecision<TOut>` — Asks the point: `answer` is the owner's own answer; each link follows in order and sees the answer as the links...
- `Links { get; } -> IReadOnlyList<PointLink>` — The links that run, in order.
- `Mode { get; } -> PointMode` — How links act on the answer.
- `Name { get; } -> string` — "\<owner id>:\<name>".
- `Owner { get; } -> string` — The id of the mod that defined the point.

## `PointDecision<TOut>` — The answer of `Point.Decide`.
- `PointDecision()`
- `PointDecision(PointOutcome Outcome, TOut Value, string? DecidedBy)`
- `DecidedBy { get; init; } -> string?` — The id of the mod whose link last changed the answer, or refused; null when no link did.
- `IsRefused { get; } -> bool` — True when `PointDecision.Outcome` is `PointOutcome.Refused`.
- `Outcome { get; init; } -> PointOutcome` — What the links did to the owner's answer.
- `Value { get; init; } -> TOut` — The answer after the links; when a link refused, the answer at that moment.
- `ValueOr(TOut refused) -> TOut` — The answer, or `refused` when a link refused.

## PointLink — One link on a point, for diagnostics and for switching it off.
- `Dispose() -> void` — Detaches the link.
- `Enabled { get; } -> bool` — False when the link was switched off, threw, or does not match the point's types.
- `Observer { get; } -> bool` — True for a link attached with Observe: it never changes the answer.
- `OffReason { get; } -> string?` — Why the link does not run, or null.
- `Order { get; } -> PointOrder` — Where the link runs among the point's links.
- `Owner { get; } -> string` — The mod that attached the link.
- `Point { get; } -> string` — The point's full name.

## PointMode — How links act on a point's answer, as the owning mod chooses.
enum: Observe, Advise, Override

## PointOrder — Where a link runs among the other links of a point: lower `PointOrder.Priority` first, then before or after the links of the named mods.
- `After { get; init; } -> IReadOnlyList<string>` — Mods whose links run before this one.
- `Before { get; init; } -> IReadOnlyList<string>` — Mods whose links run after this one.
- `static Default { get; } -> PointOrder` — The default order: priority 0, no before or after constraints.
- `Priority { get; init; } -> int` — Lower runs first.

## PointOutcome — What asking a point came to.
enum: Kept, Changed, Refused

## PointRegistry — The points and links of one set of mods.
- `AllLinks { get; } -> IReadOnlyList<PointLink>` — Every link, including those that are off.
- `Define<TIn, TOut>(string owner, string name, PointMode mode, bool allowRefuse = false) -> Point<TIn, TOut>` — Defines the point `<owner>:<name>`.
- `Defined { get; } -> IReadOnlyList<(string Name, string Owner, PointMode Mode)>` — Every defined point's name, owner and mode.
- `Extend<TIn, TOut>(string owner, string point, Func<TIn, TOut, (PointVerdict, TOut)> link, PointOrder? order = null) -> PointLink` — Attaches a link that may change the answer of `point` (a full name).
- `Log { get; set; } -> Action<string>?` — Where notes go (a link turned off, a cycle in the order).
- `Observe<TIn, TOut>(string owner, string point, Action<TIn, TOut> observer, PointOrder? order = null) -> PointLink` — Attaches a link that sees each answer and never changes it.
- `RemoveOwner(string owner) -> void` — Removes every point and link of `owner` (a mod that unloads), and foreign links to its points so their delegates and...
- `SetEnabled(string point, string owner, bool enabled) -> void` — Switches the links of `owner` on `point` off or back on (a player's choice; Enshwick keeps it in mods.toml).

## Points — Extension points between mods (see `PointRegistry`): the calling mod owns what it defines and attaches, and its points and links go when it unloads.
- `static Define<TIn, TOut>(string name, PointMode mode, bool allowRefuse = false) -> Point<TIn, TOut>` — Defines the point "\<this mod's id>:`name`".
- `static Extend<TIn, TOut>(string point, Func<TIn, TOut, (PointVerdict, TOut)> link, PointOrder? order = null) -> PointLink` — Attaches this mod's link to another mod's point, "\<owner id>:\<name>".
- `static Observe<TIn, TOut>(string point, Action<TIn, TOut> observer, PointOrder? order = null) -> PointLink` — Attaches this mod's observer to a point.
- `static Shared { get; } -> PointRegistry` — The registry every mod shares.

## PointVerdict — What a link does with the answer it is shown.
enum: Pass, Set, Refuse

## PreviewImageAttribute `1.0.0` — Kiln's Settings inspector shows a local PNG image (or an animated frame from a PNG sprite sheet) under this setting's description in Setting details.
- `PreviewImageAttribute(string path)` — A static PNG preview image, relative to the declaring mod's folder.
- `PreviewImageAttribute(string path, int frameWidth, int frameHeight, int frameCount, double framesPerSecond)` — An animated PNG sprite-sheet preview, relative to the declaring mod's folder.
- `FrameCount { get; set; } -> int` — Total frames in the sprite sheet; 0 for a static image.
- `FrameHeight { get; set; } -> int` — Height of one sprite-sheet frame in pixels; 0 for a static image.
- `FramesPerSecond { get; set; } -> double` — Playback rate in frames per second; 0 for a static image.
- `FrameWidth { get; set; } -> int` — Width of one sprite-sheet frame in pixels; 0 for a static image.
- `Path { get; } -> string` — The mod-relative PNG path as given.

## RangeAttribute — Allowed range of a number (config entry, command argument).
- `RangeAttribute(double min, double max)`
- `RangeAttribute(double min, double max, double step)` `0.2.17` — A range whose config slider moves in steps of `step` from `min` (`min`, `min + step`, `min + 2 * step`, ... up to...
- `Max { get; } -> double` — The highest allowed value (for a `TimeSpan`, in seconds).
- `Min { get; } -> double` — The lowest allowed value (for a `TimeSpan`, in seconds).
- `SoftMax { get; set; } -> bool` `0.2.26` — The high end is soft (mod API 0.2.26): the config slider stops at `RangeAttribute.Max`, but a value above it is kept...
- `SoftMin { get; set; } -> bool` `0.2.26` — The low end is soft (mod API 0.2.26): the config slider stops at `RangeAttribute.Min`, but a value below it, typed...
- `Step { get; } -> double?` `0.2.17` — The slider step given to the three-argument constructor, as given; null for `[Range(min, max)]`.
- `Unit { get; set; } -> string?` `1.0.0` — The unit of a number entry, written after its value wherever Kiln's settings form shows it ("m" shows 180 m, "%"...

## Reflected — Components by name with the game's own field layout, and checked writes (kiln.world + kiln.types).
- `static All(string component) -> IReadOnlyList<EntityId>` — Every entity that has the component (loaded entities only).
- `static Component(EntityId entity, string component) -> ReflectedValue?` — The entity's component, or null when it has none.

## ReflectedResource — One of the game's resources as a reflected struct: read fields by path, change them, put them back.
- `Bytes { get; } -> byte[]` — A copy of the bytes the game gets for the resource now.
- `Count(string path) -> int` — The number of elements of the list or array at `path`, or the length in bytes of a text.
- `Describe(int maxArray = 8) -> string` — Every field with its value, one per line (`damageSetup.dmgMod = 1.5`), lists cut after `maxArray` elements.
- `Exists { get; } -> bool` — Whether the game (or a mod) still serves this resource.
- `FindIndex<T>(string listPath, T value) -> int` `0.2.63` — Searches the list or fixed array at `listPath` for the first element equal to `value`, scanning one consistent...
- `FindIndex<T>(string listPath, string fieldPath, T value) -> int` `0.2.63` — Searches the list or fixed array at `listPath` for the first element whose field at `fieldPath` equals `value`...
- `Get<T>(string path) -> T` — The value at `path` converted to `T`.
- `GetAll<T>(string listPath) -> T[]` `0.2.63` — Reads every element of the list or fixed array at `listPath` as `T` from one consistent snapshot of the resource...
- `GetAll<T>(string listPath, string fieldPath) -> T[]` `0.2.63` — Reads `fieldPath` from every element of the list or fixed array at `listPath` as `T` from one consistent snapshot of...
- `Guid { get; } -> Guid` — The resource's GUID.
- `HeldBy(string path) -> string?` — The id of the mod that changed the field at `path` through `Overrides`, or null.
- `IsSet(string path) -> bool` — Whether the optional part at `path` is present, or the variant holds a value.
- `Original(string path) -> object?` — The value at `path` before any change made through `Overrides` (what the game has, or had when the first change was...
- `Part { get; } -> uint` — The resource's part index (0 for nearly every type).
- `Restore(string path) -> bool` — Gives the field back what it had before this mod changed it.
- `RestoreAll() -> int` — Undoes every change this mod made to this resource.
- `Set(string path, object? value) -> OverrideResult` — Changes one field (copy-on-write: the game gets the resource with your value in it).
- `this[string path] { get; set; } -> object?` — The value at `path`, as `ReflectedResource` describes.
- `Type { get; } -> GameType` — The resource's reflected type.
- `VariantType(string path) -> GameType?` — The type a variant at `path` holds (for example one component of a template), or null when empty.

## ReflectedResources — Reflected resources: `ReflectedResources.Get` a resource by GUID and type, list a type's resources, and find resources by the value of one of their fields.
- `static All(GameType type) -> IEnumerable<ReflectedResource>` — `ReflectedResources.All` with the type as a `GameType`.
- `static All(string type) -> IEnumerable<ReflectedResource>` — Every resource of a type, the game's and the mods' new ones, in the order kiln.assets lists them.
- `static Available { get; } -> bool` — Whether resources can be read: kiln.assets (with its resource hooks on, row `assets.resources`) and kiln.types are...
- `static FindByField(GameType type, string path, object? value) -> IReadOnlyList<ReflectedResource>` — `ReflectedResources.FindByField` with the type as a `GameType`.
- `static FindByField(string type, string path, object? value) -> IReadOnlyList<ReflectedResource>` — The resources of a type whose field `path` equals `value`.
- `static Get(Guid guid, GameType type, uint part = 0) -> ReflectedResource?` — `ReflectedResources.Get` with the type as a `GameType`.
- `static Get(Guid guid, string type, uint part = 0) -> ReflectedResource?` — The resource with this GUID and type (part 0 unless the type has parts), or null when the game has none.

## ReflectedValue — A reflected struct (a component, an event copy): read and write fields by path, checked against the game's types.
- `Bytes { get; } -> byte[]` — A copy of the current bytes.
- `Describe(int maxArray = 16) -> string` — Every scalar field with its value, one per line (`dataStorage[0] = 20`).
- `Entity { get; } -> EntityId` — The entity of a component view (0 for copies).
- `Get<T>(string path) -> T` — The scalar field at `path`, converted to `T` (invariant culture).
- `this[string path] { get; set; } -> object?` — A scalar field by path: bool, long, ulong or double; a nested struct as a `ReflectedValue` copy.
- `Type { get; } -> GameType` — The type of the value.

## RegistryContext `1.0.0` — The host-owned frame of Mod.OnRegistry.
- `EntryPoint { get; } -> RegistryEntryPoint` — The chosen application point.
- `Identity { get; } -> string` — Hash of code, point, pass, world and observed settings.
- `ModId { get; } -> string` — The author's mod id.
- `OffTick { get; } -> bool` — True when this pass runs off the world tick (`RegistryPassKind.ReauthoredOffTick`): a tick-thread API is refused...
- `Pass { get; } -> RegistryPassKind` — Which pass this is and where it runs: the point's own (`RegistryPassKind.Point`), or one `Registries.Reauthor` asked...
- `Phase { get; } -> RegistryPhase` — The current all-mod pass.
- `World { get; } -> RegistryWorld?` — The world's identity, or null before one exists.

## RegistryContextError `1.0.0` — Why a registry context cannot be used.
enum: Closed, Unloaded, WrongThread, WorldSettingsUnavailable, WorldChanged, ReadOnly, RuntimeExportUnavailable

## RegistryContextException `1.0.0` — A closed, retired, wrong-thread or otherwise invalid registry context.
- `RegistryContextException(RegistryContextError code, string message)` — Creates a typed context error.
- `Code { get; } -> RegistryContextError` — The machine-readable reason.

## RegistryEntryPoint `1.0.0` — When registry edits run.
enum: GameStart, ModLoad, WorldLoad, HotReload, Manual

## RegistryEntryPointsAttribute `1.0.0` — Declares the automatic points of a Mod subclass without executing its code.
- `RegistryEntryPointsAttribute(RegistryEntryPoint points)` — Declares one or more automatic points.
- `Points { get; } -> RegistryEntryPoint` — The constant flags in the declaration.

## RegistryPassKind `1.0.0` — Which pass of an entry point a callback is, and on which thread Kiln runs it (since 0.2.0-dev.32).
enum: Point, ReauthoredOnTick, ReauthoredOffTick

## RegistryPhase `1.0.0` — The registry's all-mod passes.
enum: Add, Alter, Final

## RegistryReadyPhase `1.0.0` — Completed registry snapshot readiness, separate from an author's Add/Alter/Final passes.
enum: Start, WorldLoad

## RegistryThreadOnlyAttribute `0.2.17` — Use only on the owning registry callback's thread.

## RegistryWorld `1.0.0` — A Kiln-owned world token and its save identity, when known.
- `RegistryWorld()`
- `RegistryWorld(ulong Token, WorldKind Kind, string? Id)`
- `Id { get; init; } -> string?` — The world's save folder name, when Kiln knows it and it is bound to this world; else null.
- `Kind { get; init; } -> WorldKind` — Whether it is a server or a client world.
- `Token { get; init; } -> ulong` — Kiln's process-local number for the world; never a game address.

## RenderThreadAttribute — Call this on the game's render thread only (client).

## RequiresCapabilityAttribute — Marks a member that needs a capability.
- `RequiresCapabilityAttribute(string name)`
- `Name { get; } -> string` — The capability's name, as `Capabilities.Is` takes it.

## RequiresRestartAttribute — A change of this entry only applies after the mod reloads (or the server restarts): a live edit is written to the file and reported as pending, and the running value...

## ResultEvent — An event that asks handlers for a decision: Allow, Deny or Default (Forge's `@HasResult`).
- `Allow() -> void` — Sets `ResultEvent.Result` to `EventResult.Allow`.
- `Decide(bool vanilla) -> bool` — The decision, with `vanilla` for `EventResult.Default`.
- `Deny() -> void` — Sets `ResultEvent.Result` to `EventResult.Deny`.
- `Result { get; set; } -> EventResult` — The decision so far; `EventResult.Default` until a handler sets one.

## Scheduler — Gets work onto the tick thread.
- `NextTick() -> Scheduler.NextTickAwaitable` — `await Scheduler.NextTick()` continues on the tick thread at the next step.
- `Post(Action action) -> void` — Runs `action` on the tick thread before the next step's Pre handlers.
- `SynchronizationContext { get; } -> SynchronizationContext` — The context Kiln installs while the mod's code runs on the tick thread: `await` without `ConfigureAwait(false)`...

## Scheduler.NextTickAwaitable — What `Scheduler.NextTick` returns: `await` it to continue on the tick thread at the next step.
- `NextTickAwaitable()`
- `NextTickAwaitable(Scheduler scheduler)`
- `GetAwaiter() -> Scheduler.NextTickAwaitable.Awaiter` — The awaiter the `await` uses.

## Scheduler.NextTickAwaitable.Awaiter — The awaiter of `NextTickAwaitable`.
- `Awaiter()`
- `Awaiter(Scheduler scheduler)`
- `GetResult() -> void` — Returns nothing: the await has no value.
- `IsCompleted { get; } -> bool` — Always false: the continuation is posted to the tick thread (`Scheduler.Post`).
- `OnCompleted(Action continuation) -> void` — Posts `continuation` to the tick thread.
- `UnsafeOnCompleted(Action continuation) -> void` — Posts `continuation` to the tick thread.

## ServerOnlyAttribute — Works on the server only (a dedicated server, or the host of a local game).

## ServerPhase — Where the server is in its life, as Kiln sees it.
enum: Booting, Starting, Running, Stopping, Idle

## ServerStartedEvent — The world is live (Forge's `ServerStartedEvent`): the game switched from `LoadEcsScene` to `Run` and the server world steps.
- `Source { get; } -> string` — How Kiln knew: `game-log` (the Run switch was seen), `first-step` (no log mirror), `timeout` (the switch line never...
- `Step { get; } -> ulong` — The server-world step it fired on.

## ServerStartingEvent — The server is starting: mods are loaded and the server world steps (Forge's `ServerStartingEvent`: register commands and world hooks here).
- `Step { get; } -> ulong` — The server-world step it fired on.

## ServerStoppingEvent — The server is shutting down (Forge's `ServerStoppingEvent`).
- `Reason { get; } -> string` — What triggered it: `SIGINT` (console Ctrl-C), `SIGTERM`, `SIGHUP`, `SIGQUIT`, `game-log` (the game's own shutdown...
- `Step { get; } -> ulong` — The server-world step it fired on.

## ServerWaitHandler — Runs on the thread that waits (the server loop, once a pass): `waitNanoseconds` is what the loop picked; set it to change it.
- `Invoke(ref long waitNanoseconds) -> void`

## ShowWhenAttribute `0.2.82` — The setting appears while another setting of the same class has a certain value.
- `ShowWhenAttribute(string setting, params object[] values)`
- `Greyed { get; set; } -> bool` — Keep an unused row visible and grey it out.
- `Setting { get; } -> string` — The other setting's C# name, as given.
- `Values { get; } -> IReadOnlyList<object>` — The values the other setting needs, any one of them, as given; empty: `true`.

## SkippedStart `1.0.0` — A mod Kiln does not start because the game crashed in its last start, or because its start was cut off twice in a row (`SkippedStart.CrashSeen` says which).
- `CrashSeen { get; } -> bool` — True: Kiln saw the game crash in that start.
- `Id { get; } -> string` — The mod's id within its kind.
- `Kind { get; } -> string` — Whose mod it is, as Kiln wrote it down: `"kiln"`, `"native"`, `"dllmod"`, `"greeneye"`, `"emf"`, `"set"`, `"flame"`...
- `Loader { get; } -> ModLoader` — The loader, or `ModLoader.Unknown` for a kind of a native host's own.
- `Name { get; } -> string` — The mod's display name; may be empty.
- `Since { get; } -> DateTimeOffset?` — When the start that did not return began (UTC), when known.

## SubscribeAttribute — Marks a method of a `Mod` (or of an object passed to `Events.Register`) as an event handler.
- `SubscribeAttribute(EventPriority priority = EventPriority.Normal)` — Marks the method as a handler that runs at `priority`.
- `Priority { get; } -> EventPriority` — Where the handler runs among the handlers of the event.
- `ReceiveCanceled { get; init; } -> bool` — Also run for events an earlier handler canceled.

## SwatchAttribute `1.0.0` — Kiln's settings form shows this option of an enum config entry as a colour swatch.
- `SwatchAttribute(string color)`
- `Color { get; } -> string` — The colour as given (`#RRGGBB`).

## SyncedAttribute — Marks an entry (or a whole section) of a server or common config that clients must know (Forge: a server config synced at login).

## TaskWorkerCaps — The most worker threads the task system starts each group with; 0 leaves a group as the game sizes it.
- `TaskWorkerCaps()`
- `TaskWorkerCaps(int Default, int Background)`
- `static AtMost(int workers) -> TaskWorkerCaps` — The same cap for both groups.
- `Background { get; init; } -> int` — The background group: streaming, saves and other slow work.
- `Default { get; init; } -> int` — The default group, which also sizes the ECS task queue.
- `IsEmpty { get; } -> bool` — Both groups are left as the game sizes them.

## TickEvents — Server-world tick events of one mod.
- `Post -> TickHandler?` — After the sim step, once the world's jobs have finished.
- `Pre -> TickHandler?` — Before the world's sim step.

## TickHandler — A handler of `TickEvents.Pre` or `TickEvents.Post`; it gets the step's `TickInfo`.
- `Invoke(in TickInfo tick) -> void`

## TickInfo — One server-world sim step.
- `Clock { get; } -> uint` — The game's 60 Hz tick clock.
- `ClockDelta { get; } -> uint` — Game clock advance since the previous step (60 Hz units; 2-3 on a dedicated server).
- `ClockDeltaTime { get; } -> TimeSpan` — Game time elapsed since the previous step.
- `ClockPeriod { get; } -> long` — The game's raw tick period value.
- `Step { get; } -> ulong` — Steps since the server started, from 1.
- `WallDelta { get; } -> TimeSpan` — Wall time elapsed since the previous step.
- `WallDeltaMs { get; } -> double` — Wall-clock milliseconds since the previous step started.

## TickThreadOnlyAttribute — Call this on the tick thread only.

## WorkerThreadAttribute — Runs on, or may be called from, a worker thread; never touch game state there.

## `WorldConfig<T>` — A mod's typed settings for one world (see `Config.RegisterWorld`).
- `Value { get; } -> T` — The running values: the open world's, or the defaults while no world is open.

## WorldKind `0.2.4` — The kinds of world a process runs (kiln_api.h's KILN_WORLD_* values).
enum: Server, Prediction, Client, Menu `0.2.12`

## WorldPosition — A world position in metres (x east, y up, z north).
- `WorldPosition()`
- `WorldPosition(double X, double Y, double Z)`
- `DistanceTo(WorldPosition o) -> double` — The straight-line distance to `o`, in metres.
- `static From(Vector3 v) -> WorldPosition` — A position from a `Vector3` (metres).
- `ToVector3() -> Vector3` — This position as a `Vector3` (single precision).
- `X { get; init; } -> double` — Metres east.
- `Y { get; init; } -> double` — Metres up.
- `Z { get; init; } -> double` — Metres north.
