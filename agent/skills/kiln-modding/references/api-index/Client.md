# Client (Kiln.Client)

## BuildingAction `0.2.13` — What one building input request does (kiln_client.h's `KILN_BUILDING_ACTION_*`).
enum: Select, Place, Remove, Undo, Dismantle

## BuildingInput `0.2.13` — The local player's ordinary building input: select a building item, place, remove, undo, dismantle, emitted through the game's own input path as if the player pressed it.
- `static Available { get; } -> bool` — True when building input works here: the capability row is available and this kiln.client has the members.
- `const Capability = "client.building_input" -> string` — The capability row: available only on a game client whose build has a verified input producer (ready for the first...
- `static Dismantle(EntityId prop, WorldPosition position, Quaternion rotation, Vector3? scale = null, uint expectedSession = 0) -> BuildingInputResult` — Dismantles the exact prop `prop` at the transform (the action is held for 1.2 s).
- `const MaxScale = 1024 -> float` — The largest scale component (each must be in (0, `BuildingInput.MaxScale`]).
- `static Place(WorldPosition position, Quaternion rotation, Vector3? scale = null, uint expectedSession = 0) -> BuildingInputResult` — The primary building action at the transform (the local player places what is selected).
- `const QueueTimeoutMilliseconds = 5000 -> int` — A queued request that the input path has not taken within this many milliseconds ends `BuildingInputState.TimedOut`.
- `static Remove(WorldPosition position, Quaternion rotation, Vector3? scale = null, uint expectedSession = 0) -> BuildingInputResult` — The secondary building action at the transform.
- `static Select(ItemId item, byte slot, ItemId material = default(ItemId), uint expectedSession = 0) -> BuildingInputResult` — Selects `item` (and `material`) in actionbar slot `slot` of the local player.
- `static Undo(uint expectedSession = 0) -> BuildingInputResult` — The game's own building undo.

## BuildingInputRefusal `0.2.13` — Why a building input submit was refused (`BuildingInputResult.Refusal`).
enum: None, Busy, Stale, NoLocalPlayer, ModUnloaded, Rejected

## BuildingInputRequest `0.2.13` — One submitted building input request (`BuildingInput`).
- `Action { get; } -> BuildingAction` — What the request does.
- `Cancel() -> bool` — Cancels the request when it is still the mod's latest.
- `ClientSession { get; } -> uint` — The client world session it was submitted for (`Client.ClientWorldSession`).
- `Id { get; } -> uint` — kiln.client's id of the request; never 0.
- `State { get; } -> BuildingInputState` — Where the request is now: a copy read from kiln.client (any thread, never waits).

## BuildingInputResult `0.2.13` — The answer of a `BuildingInput` submit.
- `BuildingInputResult(bool Ok, string? Reason, BuildingInputRefusal Refusal, BuildingInputRequest? Request)`
- `Ok { get; init; } -> bool` — True when the request was queued.
- `Reason { get; init; } -> string?` — Why not; null when queued.
- `Refusal { get; init; } -> BuildingInputRefusal` — Why not, as a value; `BuildingInputRefusal.None` when queued.
- `Request { get; init; } -> BuildingInputRequest?` — The queued request; null when refused.

## BuildingInputState `0.2.13` — Where a building input request is (kiln_client.h's `KILN_BUILDING_INPUT_*`).
enum: Unknown, Queued, Pressed, Dispatched, TimedOut, Cancelled

## Client — The game client: side, session state, the local player, and the client world's tick.
- `static Activity { get; } -> ClientActivity` `1.0.0` — What the player at this computer is doing: playing, typing, in a menu, on the map, dead, loading or in the main...
- `static Available { get; } -> bool` — True when the kiln.client service is there (any Kiln with hooks enabled).
- `const CharacterCapability = "characters.local" -> string` `1.0.0` — The capability row: the character this player plays can be read (a game client of a measured build; off on a...
- `static ClientWorldSession { get; } -> uint` — Client worlds since the game started (one per hosted or joined game).
- `static ClientWorldSteps { get; } -> ulong` — Client-world steps since the game started.
- `static ClipboardAvailable { get; } -> bool` `0.2.40` — `Client.CopyToClipboard` can copy here: a game client on a system with a clipboard Kiln writes (Windows, and Proton...
- `const ClipboardMaxBytes = 4096 -> int` `0.2.40` — The most UTF-8 bytes `Client.CopyToClipboard` takes (the limit of a chat line's Copy action).
- `static CopyToClipboard(string text) -> ClipboardResult` `0.2.40` — Puts `text` on the player's system clipboard, as Kiln's own Copy buttons do.
- `static GetRangedWeapon(EntityId player) -> RangedWeapon` `1.0.0` — Reads a loaded player's ranged weapon now, including your own predicted hand.
- `static HasLocalPlayer { get; } -> bool` — Whether `Client.LocalPlayer` can be known on this game build.
- `static InGame { get; } -> bool` — In game (hosting or joined).
- `static IsClient { get; } -> bool` — True in the game client (enshrouded.exe), false on a dedicated server.
- `static IsClientThread { get; } -> bool` — True on the thread that steps the client world (the game's main thread).
- `static IsDedicatedServer { get; } -> bool` — True on a dedicated server (enshrouded_server.exe).
- `static IsHosting { get; } -> bool` — This client hosts the world (single player or co-op host).
- `static IsRemote { get; } -> bool` — This client joined a world hosted elsewhere.
- `static LocalPlayer { get; } -> EntityId` — The local player's entity, `EntityId.None` in the menu, while loading, before the player spawned, or on a server.
- `static NextTick() -> Client.NextTickAwaitable` — `await Client.NextTick()` continues on the main thread at the next client-world step.
- `static OpenUrl(string url) -> Task<UrlOpenResult>` `0.2.30` — Asks the player (a Kiln dialog showing the full host and "Open" / "Copy" / "Cancel") and opens `url` in the system...
- `const PlayersCapability = "characters.client_players" -> string` `1.0.0` — The capability row: the other players of the world can be listed on a game client (a measured build; off on a...
- `static Post(Action work) -> void` — Runs `work` on the game's main thread before the client world's next step.
- `const RangedWeaponCapability = "characters.ranged" -> string` `1.0.0` — The game client can read ranged weapons.
- `static RangedWeaponChanged -> Action<EntityId, RangedWeapon>?` `1.0.0` — A loaded player's hand, item or ranged action changed.
- `static ServerWorldSession { get; } -> uint` — Server worlds since the game started (one per hosted game).
- `static State { get; } -> ClientState` — What runs right now.
- `static Tick -> TickHandler?` — One client-world step (about 60 a second while in game; nothing in the menu), on the game's main thread.
- `static TryGetCharacter(out LocalCharacter character) -> bool` `1.0.0` — The character the local player plays in the world the game is in (hosting or joined, a server without Kiln or the...
- `static TryGetOtherPlayers(out IReadOnlyList<ClientPlayer> players) -> bool` `1.0.0` — The other players in the world, as this game client knows them: hosting or joined, a server without Kiln or the mod too.

## Client.NextTickAwaitable — What `Client.NextTick` returns: await it to continue on the main thread at the next client-world step.
- `GetAwaiter() -> Client.NextTickAwaitable.Awaiter` — The awaiter that posts the continuation to the next client-world step.

## Client.NextTickAwaitable.Awaiter — The awaiter of `NextTickAwaitable`.
- `GetResult() -> void` — Nothing to return: awaiting only waits for the next step.
- `IsCompleted { get; } -> bool` — Always false: the continuation never runs inline.
- `OnCompleted(Action continuation) -> void` — Queues `continuation` to run on the main thread at the next client-world step.
- `UnsafeOnCompleted(Action continuation) -> void` — The same as `Awaiter.OnCompleted`: queues `continuation` for the next client-world step.

## Client.Sessions `1.0.0` — The game client's main menu.
- `static Access { get; } -> WorldAccess?` — The player's Session Mode at the last menu read, including Offline.
- `static Busy { get; } -> bool` — A start or join is underway, including one the player requested.
- `static Cancel() -> MenuResult` — Cancel your own pending selection, or retract Join in the same menu callback.
- `static Characters { get; } -> IReadOnlyList<MenuSave>` — Existing local and cloud characters.
- `static GameError { get; } -> byte?` — The game's own error window kind for GameError.
- `static Join(string address, ReadOnlySpan<char> password = default(ReadOnlySpan<char>)) -> MenuResult` — Join from a menu callback.
- `static LastAccess { get; } -> WorldAccess?` — Access used for the last successful hosted start.
- `static LastCharacter { get; } -> ushort?` — Character slot used for LastWorld.
- `static LastMode { get; } -> WorldMode?` — How LastWorld was opened.
- `static LastServer { get; } -> string?` — Last successful server observed, as an endpoint for Join.
- `static LastWorld { get; } -> ushort?` — Slot of the last own world observed, or null.
- `static Ready { get; } -> bool` — The main menu or Play Selection is drawn and able to take a request.
- `static Result { get; } -> MenuResult` — The outcome of your latest accepted request.
- `static StartWorld(ushort world, ushort character, WorldMode mode, WorldAccess? access = null) -> MenuResult` — Start an existing world with a character from the lists.
- `static Worlds { get; } -> IReadOnlyList<MenuSave>` — Existing local and cloud worlds.

## ClientActivity `1.0.0` — One answer to "what is the player doing" (`Client.Activity`).
- `ClientActivity()`
- `ClientActivity(ClientActivityKind Kind, bool? AreaLoaded)`
- `AreaLoaded { get; init; } -> bool?` — The game has finished loading the world round the player; null when Kiln cannot tell (no world, or a game build...
- `DisplayName { get; } -> string` — What to show: "Playing", "In a menu" and so on; "Unknown" when Kiln cannot tell.
- `Kind { get; init; } -> ClientActivityKind` — What the player is doing; `ClientActivityKind.Unknown` when Kiln cannot tell.

## ClientActivityKind `1.0.0` — What the player at this computer is doing (`ClientActivity.Kind`).
enum: Unknown, MainMenu, Loading, Playing, Typing, Menu, Map, Dead

## ClientPlayer `1.0.0` — Another player, as a game client knows them (`Client.TryGetOtherPlayers`).
- `ClientPlayer(EntityId Entity, string Name, bool IsLoaded, WorldPosition? Position)`
- `DisplayName { get; } -> string` — What to show: `ClientPlayer.Name`, or "Player" and the entity's number while the name is not known.
- `Entity { get; init; } -> EntityId` — The player's entity: the same id in the server's world, so a client and the mod's server side can talk about the...
- `IsLoaded { get; init; } -> bool` — The character is in this client's world (the server sends it here): its position is known and its entity can be read...
- `Name { get; init; } -> string` — The character's name; "" while this client has not seen it since it entered the world.
- `Position { get; init; } -> WorldPosition?` — Where the character is; null unless `IsLoaded`.

## ClientState — What runs in this process.
enum: Menu, DedicatedServer, Hosting, Remote

## ClipboardResult `0.2.40` — What `Client.CopyToClipboard` did.
enum: Copied, Refused, Busy, Unavailable

## Crosshair `0.2.22` — The game client's own crosshair hit, read-only: hit or miss, world position, surface normal, distance, the hit entity and the voxel material, with the client session...
- `static Available { get; } -> bool` — True when the crosshair can be read here: the capability row is on and kiln.client.crosshair is there.
- `const BusyRetries = 3 -> int` — How often `Crosshair.Read` asks again when a sample was being published.
- `const Capability = "client.crosshair" -> string` — The capability row: available on a game client whose build has the game's crosshair trace verified (hooked at the...
- `static FreshFor { get; } -> TimeSpan` — A sample older than this is stale (kiln_client_crosshair.h's `KILN_CROSSHAIR_FRESH_NS`: about 15 client steps).
- `static Read(out CrosshairReason reason) -> CrosshairHit?` — The newest sample, fresh or not; null when there is none to give (`reason` says why).
- `static TryGet(out CrosshairHit hit) -> bool` — A fresh sample of the live client session, hit or miss.

## CrosshairHit `0.2.22` — One copy of the game's own crosshair hit: what the stock cursor and HUD see under the screen's centre, from the local player's camera along its forward axis.
- `Age { get; init; } -> TimeSpan` — How old the sample was when it was read, rounded up to a whole tick (100 ns).
- `ClientSession { get; init; } -> uint` — The client world session of the sample (`Client.ClientWorldSession`).
- `ClientStep { get; init; } -> ulong` — The client world's step count at the sample (`Client.ClientWorldSteps`).
- `Distance { get; init; } -> float?` — Metres from the trace's start to the hit.
- `Entity { get; init; } -> EntityId` — The game's entity of the hit (a creature, a prop, a placed object), `EntityId.None` for terrain and without a hit.
- `Equals(CrosshairHit other) -> bool`
- `GameStatus { get; init; } -> uint` — The game's own result byte: 0 hit, 31 nothing within reach, 21 no usable camera direction.
- `HasEntity { get; } -> bool` — True when the hit is an entity (`CrosshairHit.Entity` is not `EntityId.None`).
- `IsFresh { get; } -> bool` — True when the sample was at most `Crosshair.FreshFor` old when it was read.
- `IsHit { get; init; } -> bool` — The game's trace hit something within its reach.
- `Normal { get; init; } -> Vector3?` — The surface normal at the hit, unit length.
- `static operator !=(CrosshairHit left, CrosshairHit right) -> bool`
- `static operator ==(CrosshairHit left, CrosshairHit right) -> bool`
- `Position { get; init; } -> WorldPosition?` — The hit point in world metres: the game's own ray hit on the voxel or physics collider surface, moved 1 cm either...
- `Sequence { get; init; } -> ulong` — Game traces copied since the game started; never 0 for a sample.
- `VoxelMaterial { get; init; } -> byte?` — The voxel material id the game reports for the hit surface (terrain and voxel building cells; some colliders carry...

## CrosshairReason `0.2.22` — Why `Crosshair.Read` has no fresh sample (kiln_client_crosshair.h's `KILN_CROSSHAIR_REASON_*`).
enum: None, NoSample, Busy, Stale, Faulted

## GameAction `0.2.28` — The game's own digital actions, after its rebinding and controller mapping, decoded from the local player's input record.
enum: PrimaryAttack, SecondaryAttack, Block, Dodge, Jump, Interact, Sneak `0.2.56`, Sprint `0.2.62`, Special `0.2.68`, Glide `1.0.0`, SecondaryButton `0.2.80`

## GameInput `0.2.28` — Reads and changes the local player's game actions where the game has resolved its own input (rebinding, controllers, menus and focus included).
- `static Available { get; } -> bool` — A client with a local player, and the game's input sites resolved here (capability `client.game_input`).
- `static HeldItem { get; } -> ItemId?` `0.2.45` — The item the local player held at the last sample, or null.
- `static HotbarSlot { get; } -> int?` `0.2.71` — The local player's selected action bar (hotbar) slot, or null when Kiln has no read of it.
- `static IsHeld(GameAction action) -> bool` — Whether `action` was held at the last sample.
- `static IsHeldInGame(GameAction action) -> bool` `1.0.0` — Whether `action` is down in what the game itself gets: held by the player's keys or controller, or by any mod.
- `static Movement { get; } -> GameMovement?` `1.0.0` — The local player's movement input at the newest client step, or null where Kiln cannot read it (a server, a build...
- `static OnSample(GameInputHandler handler) -> IDisposable` — Calls `handler` for each local input sample until the returned handle is disposed.
- `static OnSampleWith(GameInputHandler handler, GameInputOptions options) -> IDisposable` `0.2.68` — Calls `handler` for each local input sample until the returned handle is disposed, with `options`.
- `static Play(GameInputOptions options = GameInputOptions.None) -> GameInputPlayer` `0.2.68` — A new `GameInputPlayer`: presses, holds and releases of the local player's actions, a direction for them and the...
- `static Repeat(GameAction action, TimeSpan interval, Func<bool>? whileHeld = null) -> IDisposable` — Presses and releases `action` every `interval` (at least 50 ms) while `whileHeld` is true (default: while the action...
- `static TapOrHold(GameTapOrHoldOptions options) -> IDisposable` `1.0.0` — Tap or hold on one of the game's own inputs: the game does not get the input until it is decided, then gets one...
- `static WasPressed(GameAction action) -> bool` — Whether `action` went down at the last sample.

## GameInputGate `0.2.68` — Where a `GameInput` sample stands: open, or the gate that is closed.
enum: Open, NotPlaying, GameMenu, KilnUi, Unfocused, Unknown

## GameInputHandler `0.2.28` — Called for each input sample of the local player (`GameInput.OnSample`), on the game's main thread inside its input writer.
- `Invoke(ref GameInputSample sample) -> void`

## GameInputOptions `0.2.68` — What a `GameInput` subscription or `GameInputPlayer` asks for beyond the default.
enum: None, WhileUnfocused

## GameInputPlayer `0.2.68` — Plays the local player's game actions from a mod's own code: presses, holds and releases (each with a direction if asked), and the action bar's slot, each answered...
- `Dispose() -> void` — Ends the player: every action it holds goes up at once, and its unfinished steps answer `GameInputRefusal.Ended`.
- `Hold(GameAction action) -> Task<GameInputResult>` — Holds `action` down from the next sample until `GameInputPlayer.Release` (of this player) lets it go.
- `Hold(GameAction action, Vector2 direction) -> Task<GameInputResult>` — Holds `action` down with the movement stick toward `direction` until `GameInputPlayer.Release` lets it go.
- `IsHeld(GameAction action) -> bool` `0.2.71` — Whether this player keeps `action` down: a `GameInputPlayer.Press` not yet up or a `GameInputPlayer.Hold` not yet...
- `Options { get; } -> GameInputOptions` — What this player asked for beyond the default (`GameInput.Play`).
- `Press(GameAction action, Vector2 direction, int samples = 1) -> Task<GameInputResult>` — Presses `action` with the movement stick held toward `direction` while it is down: a dodge that way for...
- `Press(GameAction action, int samples = 1) -> Task<GameInputResult>` — Presses `action`: down for `samples` samples, then up at the next one, as a real key pressed that long.
- `Release(GameAction action) -> Task<GameInputResult>` — Lets go of this player's `GameInputPlayer.Hold` of `action`: the action goes up at the next sample, with the game's...
- `SelectAmmo(int index) -> Task<GameInputResult>` `0.2.70` — Chooses the spell of the staff in hand, as the game's own selection keys and its spell wheel do while aiming...
- `SelectSlot(int slot) -> Task<GameInputResult>` — Selects the action bar's (hotbar's) slot `slot` (0: the first), as a slot key does.
- `StepAmmo(int step) -> Task<GameInputResult>` `0.2.70` — Moves the choice of `GameInputPlayer.SelectAmmo` by `step` (+1 the next spell, arrow, bait or material, -1 the...
- `StepSlot(int step) -> Task<GameInputResult>` — Moves the action bar's (hotbar's) selection by `step` slots (+1 the next, -1 the previous), as a mouse wheel notch does.

## GameInputRefusal `0.2.68` — Why a `GameInputPlayer` step did not play (`GameInputResult.Refusal`).
enum: None, Gate, Skipped, Changed, NoPlayer, WorldEnded, Ended, Unsupported, Blocked, Down, NotDown, Fault, NotListed `0.2.71`

## GameInputResult `0.2.68` — The answer to one `GameInputPlayer` step: played, or refused and why.
- `Gate { get; } -> GameInputGate` — The gate at the sample that decided it (for a step refused at once, the gate then).
- `Ok { get; } -> bool` — True when the step played: every sample of it was written, and the game's input message sent what Kiln wrote.
- `Reason { get; } -> string?` — Why not, in words; null when `GameInputResult.Ok`.
- `Refusal { get; } -> GameInputRefusal` — Why not, as a value; `GameInputRefusal.None` when `GameInputResult.Ok`.
- `Samples { get; } -> int` — The samples Kiln wrote for it: the down samples and the up sample (0 when it never started).
- `Unchecked { get; } -> bool` — `GameInputResult.Ok`, but the game's input message for the step's last sample was not seen (the next sample came...

## GameInputSample `0.2.28` — One input sample of the local player, in the game's input writer, after the game resolved it.
- `BowFullyDrawn { get; } -> bool` — A bow draw has reached its effective charge duration (ActionSpeed included).
- `Gate { get; } -> GameInputGate` `0.2.68` — The sample's gate: `GameInputGate.Open`, or `GameInputGate.Unfocused` at a sample that asks only the handlers...
- `HeldItem { get; } -> ItemId?` `0.2.45` — The item the local player holds, or null when nothing is held.
- `HeldKind { get; } -> ActionKind?` — The `ActionKind` of the held item (Melee, Bow, Tool), or null.
- `IsHeld(GameAction action) -> bool` — The action as the game sampled it (before handlers).
- `Player { get; } -> EntityId` — The local player.
- `Press(GameAction action) -> void` — Sets `action` for this sample.
- `Release(GameAction action) -> void` — Clears `action` for this sample.

## GameMovement `1.0.0` — The local player's movement input at the newest client step (`GameInput.Movement`): right and forward positive, each -1..1, from where the camera looks.
- `GameMovement()`
- `GameMovement(Vector2 Player, Vector2 Game, bool Shared)`
- `Game { get; init; } -> Vector2` — What the game gets: the same, or what a mod put there (a movement share, a `GameInputPlayer` step's direction).
- `Player { get; init; } -> Vector2` — What the player's keys and controller say.
- `Shared { get; init; } -> bool` — A movement share (`GameInput.Share` with `GameInputChannels.Movement`) wrote `Game`.

## GameTapOrHoldDecision `1.0.0` — What `GameInput.TapOrHold` decided.
enum: Tap, Hold

## GameTapOrHoldOptions `1.0.0` — What `GameInput.TapOrHold` watches and what it does with the decision.
- `Decided { get; init; } -> Action<GameTapOrHoldDecision>?` — Told each decision, on the game's main thread, at the step the press is sent.
- `Hold { get; init; } -> IReadOnlyCollection<GameAction>` — Pressed for the game when it was a hold; may be empty.
- `HoldTime { get; init; } -> TimeSpan` — How long it must stay down to be a hold.
- `Source { get; init; } -> IReadOnlyCollection<GameAction>` — The input: these actions newly down together at one step (one key or button can be bound to several, as jump and...
- `Tap { get; init; } -> IReadOnlyCollection<GameAction>` — Pressed for the game when it was a tap; may be empty.
- `TapGap { get; init; } -> TimeSpan` — A tap is sent only once the `GameTapOrHoldOptions.Tap` actions have been up this long (the game ignores a second...
- `When { get; init; } -> Func<bool>?` — Asked at each step, except while the player still keeps a decided hold down: false leaves the input to the game.

## LocalCharacter `1.0.0` — The character a player plays on this computer (`Client.TryGetCharacter`).
- `LocalCharacter()`
- `LocalCharacter(Guid Id, string Name, uint ClientWorldSession)`
- `ClientWorldSession { get; init; } -> uint` — The world it is playing (`Client.ClientWorldSession`).
- `DisplayName { get; } -> string` — What to show: `LocalCharacter.Name`, or "Character" when there is none; never null.
- `Id { get; init; } -> Guid` — The game's CharacterId: the same for this character on every server and world, across restarts and a rename, so it...
- `Name { get; init; } -> string` — Its name as the game's character list shows it (not the platform's user name); "" when the game has none.

## MenuResult `1.0.0` — A menu request's immediate answer, or its latest outcome in `Sessions.Result`.
enum: Unavailable, Idle, Pending, Started, Cancelled, Busy, InWorld, NotReady, Invalid, SelectionChanged, GameError, TooLate, ModUnloaded, WrongThread, AccessUnavailable

## MenuSave `1.0.0` — A world or character in the game's save list.
- `Cloud { get; } -> bool` — True for a cloud save.
- `DisplayName { get; } -> string` — The name in the save list, or a slot number if unnamed.
- `Slot { get; } -> ushort` — Pass this identifier to StartWorld.

## RangedWeapon `1.0.0` — One player's hand as this client sees it.
- `RangedWeapon()`
- `RangedWeapon(RangedWeaponStep Step, RangedWeaponKind Kind, ItemId Item)`
- `InHand { get; } -> bool` — True while the player holds a bow, staff or wand, even before aiming.
- `Item { get; init; } -> ItemId` — The item type in hand, or `ItemId.None`.
- `Kind { get; init; } -> RangedWeaponKind` — Which kind is in hand, or None.
- `Known { get; } -> bool` — False while unloaded, unreadable or outside a client world.
- `Step { get; init; } -> RangedWeaponStep` — The ranged action, independent of a weapon selected on the bar.

## RangedWeaponKind `1.0.0` — The ranged weapon in a player's hand on this client.
enum: None, Bow, Staff, Wand

## RangedWeaponStep `1.0.0` — The game's ranged action on this client.
enum: Unknown, Holster, Aim, AimAndCharge, Fire, FireEaseOut

## SteamGuard `1.0.0` — The achievement guard: while it is on, the game client's own call that reports an achievement to Steam is dropped, so a character or world changed by a test or an...
- `const Capability = "steam.achievement_guard" -> string` — Capability and sigdb feature name.
- `static Hold(string reason) -> IDisposable` — Turns the guard on while the returned hold is not disposed, like `SteamGuard.TryHold`, and throws when it cannot...
- `static Latch(string reason) -> bool` — Turns the guard on until the game exits.
- `static Protecting { get; } -> bool` — True only when the guard is available, its hook is in, its target is verified and it is on, all from one read.
- `const ProtectingCapability = "steamguard.protecting" -> string` — The capability row that says whether the guard protects in this session: pending until the first latch or hold...
- `static Status { get; } -> SteamGuardStatus` — The guard's state, read now.
- `static TryHold(string reason, out IDisposable? hold) -> bool` — Turns the guard on while `hold` is not disposed.

## SteamGuardStatus `1.0.0` — One read of the achievement guard's state (`SteamGuard.Status`).
- `SteamGuardStatus()`
- `SteamGuardStatus(bool Available, bool HookInstalled, bool TargetVerified, bool Active, long Dropped, long Passed, string Reason)`
- `Active { get; init; } -> bool` — A `SteamGuard.Latch` or at least one `SteamGuard.TryHold` is on.
- `Available { get; init; } -> bool` — The kiln.steamguard service is there and answered: a game client with hooks enabled.
- `Dropped { get; init; } -> long` — Achievement reports dropped while active, since the game started.
- `HookInstalled { get; init; } -> bool` — kiln.hooks reports the guard's link in place on the game's achievement call.
- `Passed { get; init; } -> long` — Achievement reports passed on to Steam while installed and not active, since the game started.
- `Reason { get; init; } -> string` — Why the guard is not protecting, or what keeps it on.
- `TargetVerified { get; init; } -> bool` — The game's achievement call was found once by its signature, its bytes are the ones the signature names, and a...

## UrlOpenResult `0.2.30` — What `Client.OpenUrl` did.
enum: Opened, Declined, Refused, Unavailable

## WorldAccess `1.0.0` — Who can join a world, as set on the player's Session Mode screen.
enum: Offline, InviteOnly, Friends, Public

## WorldMode `1.0.0` — How to open an existing world from the main menu.
enum: Offline, Hosted
