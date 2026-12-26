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
- `static Available { get; } -> bool` — True when the kiln.client service is there (any Kiln with hooks enabled).
- `static ClientWorldSession { get; } -> uint` — Client worlds since the game started (one per hosted or joined game).
- `static ClientWorldSteps { get; } -> ulong` — Client-world steps since the game started.
- `static ClipboardAvailable { get; } -> bool` `0.2.40` — `Client.CopyToClipboard` can copy here: a game client on a system with a clipboard Kiln writes (Windows, and Proton...
- `const ClipboardMaxBytes = 4096 -> int` `0.2.40` — The most UTF-8 bytes `Client.CopyToClipboard` takes (the limit of a chat line's Copy action).
- `static CopyToClipboard(string text) -> ClipboardResult` `0.2.40` — Puts `text` on the player's system clipboard, as Kiln's own Copy buttons do.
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
- `static Post(Action work) -> void` — Runs `work` on the game's main thread before the client world's next step.
- `static ServerWorldSession { get; } -> uint` — Server worlds since the game started (one per hosted game).
- `static State { get; } -> ClientState` — What runs right now.
- `static Tick -> TickHandler?` — One client-world step (about 60 a second while in game; nothing in the menu), on the game's main thread.

## Client.NextTickAwaitable — What `Client.NextTick` returns: await it to continue on the main thread at the next client-world step.
- `GetAwaiter() -> Client.NextTickAwaitable.Awaiter` — The awaiter that posts the continuation to the next client-world step.

## Client.NextTickAwaitable.Awaiter — The awaiter of `NextTickAwaitable`.
- `GetResult() -> void` — Nothing to return: awaiting only waits for the next step.
- `IsCompleted { get; } -> bool` — Always false: the continuation never runs inline.
- `OnCompleted(Action continuation) -> void` — Queues `continuation` to run on the main thread at the next client-world step.
- `UnsafeOnCompleted(Action continuation) -> void` — The same as `Awaiter.OnCompleted`: queues `continuation` for the next client-world step.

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
enum: PrimaryAttack, SecondaryAttack, Block, Dodge, Jump, Interact, Sneak `0.2.56`, Sprint `0.2.62`, Special `0.2.68`, SecondaryButton `upcoming`

## GameInput `0.2.28` — Reads and changes the local player's game actions where the game has resolved its own input (rebinding, controllers, menus and focus included).
- `static Available { get; } -> bool` — A client with a local player, and the game's input sites resolved here (capability `client.game_input`).
- `static HeldItem { get; } -> ItemId?` `0.2.45` — The item the local player held at the last sample, or null.
- `static HotbarSlot { get; } -> int?` `0.2.71` — The local player's selected action bar (hotbar) slot, or null when Kiln has no read of it.
- `static IsHeld(GameAction action) -> bool` — Whether `action` was held at the last sample.
- `static OnSample(GameInputHandler handler) -> IDisposable` — Calls `handler` for each local input sample until the returned handle is disposed.
- `static OnSampleWith(GameInputHandler handler, GameInputOptions options) -> IDisposable` `0.2.68` — Calls `handler` for each local input sample until the returned handle is disposed, with `options`.
- `static Play(GameInputOptions options = GameInputOptions.None) -> GameInputPlayer` `0.2.68` — A new `GameInputPlayer`: presses, holds and releases of the local player's actions, a direction for them and the...
- `static Repeat(GameAction action, TimeSpan interval, Func<bool>? whileHeld = null) -> IDisposable` — Presses and releases `action` every `interval` (at least 50 ms) while `whileHeld` is true (default: while the action...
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

## UrlOpenResult `0.2.30` — What `Client.OpenUrl` did.
enum: Opened, Declined, Refused, Unavailable
