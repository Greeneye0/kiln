# The game client (`enshrouded.exe`): what Kiln needs to know

Build: Steam build 26404966, `enshrouded.exe` sha256 `ce6fdba63e27744943b695921383a29133285d359e07671f6ca33a47e2147618`,
CodeView `3DDA78E3796049C0B30CD1604A0E7846-205`. Static analysis of a copy (python + capstone, `tools/sigport/*`), the
game's own logs in the client folder, EMF 0.3.3 docs (`ENGINE_MAP.md`, client builds 1269579/1273043; MIT) and the
ShroudForge client profile `modules/game-runtime/profiles/enshrouded/client/26404966.json` (MIT). RVAs are this build's.
Runtime confirmation: section "Runtime" below. Lines marked (static)
were not observed directly.

## Identity and boot
- PE: `.text` 0x1000..0x13ce6f0 plaintext, entry point 0x2a05310 inside a SteamStub `.bind` section (RX). Kiln's entry
  gate (ShroudForge `startup_gate.h`, which ShroudForge used on this client) patches the 14 entry bytes and restores
  them before the stub runs, so the stub sees its own code unchanged; it then runs the DRM check and jumps to the real
  entry in `.text`. Kiln boots before the stub (it reads `.text` and hooks it then). The SteamStub 3.1 header
  (XOR-decoded at entry - 0xF0, signature 0xC0DEC0DF, app id 1203620) has flags 0x6 = NoModuleVerification |
  NoEncryption, original entry 0x134ab78: the stub neither decrypts nor checksums `.text`, so early hooks are invisible
  to it; it only does the ownership and debugger checks. (static)
- shroudlink's client addon, which Kiln's start lets finish its scans while the entry point is held, calls one game
  function during them: its item-tooltip state init (`48 8B 05 ?? ?? ?? ?? 33 D2 48 89 41 08`, one match, RVA 0xb1f1a0
  on build 26430625, `5d9ef2f1…`). It is a leaf that only fills the caller's buffer with zeros and with one 8-byte value
  it reads (13 times) from `.rdata` 0x1d8a7b8: read-only, not in the IAT, no base relocation, 0 in the file, and the stub
  does not touch `.rdata` (flags 0x6 on this build too). So the value is constant; calling it before the game's own
  start-up code changes nothing. (static)
- Imports `DINPUT8!DirectInput8Create` and `dbghelp!MiniDumpWriteDump`, like the server: the same proxy works.
- Side detection: the RSDS PDB path is `...\games\game38\game38_client\...\enshrouded.pdb` (server:
  `...\game38_server\...\enshrouded_server.pdb`). The core uses the PDB file name, then the exe name
  (`image.cpp: detect_side`).
- DLL load order: GE-Proton11-11's wine (11.0) loads a native `dinput8.dll` from the game folder without any override.
  Test: the client-core lab server started as `WINEDLLOVERRIDES="mshtml=" wine ./enshrouded_server.exe` (no dinput8
  entry; neither prefix has one in `[Software\\Wine\\DllOverrides]`) booted Kiln normally (`kiln.log`: "boot complete",
  "first server-world step"). Proton's launcher adds no dinput8 override for app 1203620 (`proton`: only CW-bug
  entries for other app ids). A Steam entry for 1203620 can carry
  `WINEDLLOVERRIDES="dinput8,dbghelp,winmm=n,b" DXVK_FRAME_RATE=117 %command%` (left from ShroudForge), which also
  works. Older Proton/Wine builds may need the override: keep it as the documented fallback.

## Same engine, same server code
The client exe contains the server-world code (it hosts single player and co-op games). The world struct layout is the
server's (`world.storage` 0xE179C0, kind at storage+8, clock +0x4DC, period +0x4C0, singleton map +0x7462F8, programs
+0x746350 / 0xE16F50; ShroudForge's profile agrees: `executionEntityManagerOffset` 14776768 = 0xE179C0,
`executionModeOffset` 0xE179C8 = kind).

`tools/sigport/sidecompare.py <server exe> <client exe>` resolves both sides' definitions and compares every symbol found
on both sides instruction by instruction (registers kept; large displacements, rip-relative operands and branch targets
masked) over its .pdata function (all of `server.d` at that time):

- 111 symbols resolve on both sides, 105 of them structurally identical (similarity >= 0.95).
- Core set (`server.json`): all 11 resolve with unchanged patterns and are identical: SimStep 0xa2c580, WaitWorldJobs
  0xa2d6f0 (WaitTaskGroup 0x8f0a50), GetComponent 0x9b2de0, GetEntityTransform 0x9b3dd0, GetTemplateComponent 0x9b3b70,
  SpawnWrapper 0x984d90, GameLog 0x8b53f0, AddLogListener 0x885db0, RegisterSingleton 0x9e26a0 (+ all field probes).
- Below 0.95: `chat/ServerReceive` 0.64 (same function: same GameServer offsets +0x10/+0x1d0/+0x1698..., the client
  build keeps the GameServer in r15 instead of r13, has a 0x2C0 smaller frame and two log calls fewer);
  `chat/ReceiveAddLine`, `saves/RetAutosave`, `saves/Save2WriteWorld` (mid-function sites: compared from the site to the
  function's end); `time/WeatherRemoveInstance` 0.55 (really different: weather instance stride 0x50 vs 0x48).
- Features: 61 on the server; before the client overlays 54 of them also resolved on the client (off: `time.weather`,
  `saves.write`, `saves.reasons`, `gameplay.build`, `chat.receive`, `time.sync_probe`; `net.kick/players/transport`
  belong to the server-only `net.json`: the client uses its own standalone `client.d/net.json` with
  `net.client`/`net.host`). With the overlays below, everything but `time.weather` (and `content.loot`, then off on
  the server too) was on: 115 symbols on both sides, 108 identical. Client only: `world.lifecycle`,
  `client.local_player`, `net.client`, `net.host`. Since then `client.d/time.json` ports `time/WeatherUpdate` for the
  client, and the newest client record (26430625, `sigdb/builds/client/5d9ef2f1….json`) has all 177 features on,
  `time.weather` and `content.loot` included.

Ported for the client (`sigdb/symbols/client.d/`, overlays over `server.d`):
- `chat.json`: ReceiveAddLine. Client site 0xe61fea in ServerReceive 0xe61540:
  `49 8B 57 {gs.chat:d8} 4C 8D 4D ?? 48 89 44 24 40 48 8D 8D ?? ?? ?? ?? 8B 85 ...  C6 45 ?? 00 E8 {ChatLogAdd:rel32}`
  (server: `49 8B 55 ..`, `48 8D 4D ??`). Also captures `chat/gs.chat` = 0x60, which the whole chat service needs.
- `time.json`: ServerGameDaytimeSync 0x4a1bc0. Its tail `4D 8B 80 {sg.daytime:d32} E9 {DaytimeSyncIfChanged:rel32} CC`
  matches twice in the client (0xd2f3a6 is another function); anchored on the int3 before it, offset 1.
  `sg.daytime` = 0x2D0 as on the server.
- `saves.json`: Save2WriteWorld 0xe1b470 (same prologue) keeps its first argument in rsi (server rdi), and that object
  is much larger in the client: guid +0xB72A4, slot +0xB7297, result +0xB729C (server +0xEC, +0xDF, +0xE4; EMF found
  +0xB729C/+0xB7297 on client 1273043). The four field probes are re-cut with the ModRM bytes open (they match on both
  exes). RetPlayerLeave 0xe61c83: `42 C6 84 38 EA 01 00 00 04 E8` (server `.. 28 ..`, r13 vs r15).
- `gameplay.json`: the op.player probe after EmitEvent (0x49313e): the client does not reload rsi from the stack and its
  local sits at rsp+0x40; op.player = 0x14C on both.
- Not ported: `time/WeatherUpdate` (server 0xa23810). The client's 0xaac5a0 (the only caller of WeatherUpdateLayers
  0xaac170) is a larger function: client-side phenomena after the layer update (`cmp dword [rdi+8], 1`, a loop over
  `[rdi+0x88]`), and WeatherRemoveInstance 0xaa9f70 indexes instances with stride 0x50 (server 0x48). The mode field
  stays at +8 (`39 6F 08` / server `83 7B 08 00`). kiln.time's weather ops are server-struct code: its owner decides.

## Worlds in the client
Kinds (u8 at storage+8): 0 server, 1 prediction, 2 client (EMF; log tags `ecss`, `ecsp`, `ecsc`).

- WorldCreate 0x983060 `(desc*) -> world*`: allocates 0x15FD3C0 bytes, constructs, `world+0xE179C8 = desc[0]` (the only
  write of the kind byte in .text), returns the world. Two callers:
  - 0xe53b7f in GameServer init 0xe53930: the server world, stored at `GameServer+0x1D0` (EMF: GameServer init).
  - 0x84cf96 in 0x84ccc0 (`mov byte [rbp], 2`): the client world, stored at `GameClient+0x1D0`.
- WorldDestroy 0x9a1ea0 `(world)`: `cmp byte [rcx],3; mov byte [rcx],3` (state "shutting down"), tears the world down
  and tail-jumps the allocator's free with the world. Callers: 0xe517c9 in the GameServer teardown 0xe51680
  (`mov rcx,[rbx+0x1d0]; call; mov [rbx+0x1d0], rbp`) and 0x84ea37 in the GameClient teardown 0x84e9e0 (same shape).
  The same function exists on the dedicated server at 0x63de10 (pattern unique on both; the server sigdb does not use it
  yet). Pattern (`client.json`): `48 89 5C 24 08 48 89 6C 24 10 48 89 74 24 18 57 41 54 41 55 41 56 41 57 48 83 EC 40
  80 39 03 48 8B F9 74 03 C6 01 03 4C 8D B1 {world.storage:d32} 45 33 FF 45 38 7E {storage.kind:d8} 0F 85`.
- SimStep 0xa2c580 has three callers, as on the server:
  - 0xa2c4ee in 0xa2c4b0: `if (world.state == 2 && !byte[world+0x15F55CC]) SimStep(storage, 1)`; called twice from the
    GameServer update 0xe5f990. The server world.
  - 0xa1fbbe in 0xa1fa00 "world update" (no direct callers: called indirectly): `ticked = tick(+0xE17E9C) !=
    prev(+0xE17EA0)`, so a frame without a new tick calls SimStep with ticked = 0 (Kiln skips those).
  - 0xa28445 in 0xa282e0 (from 0xa00d00, from 0xa1fa00 with `world+0x15F56C0`): a sub-world stepped with the parent;
    likely the prediction world (EMF: "pointer to a second storage (prediction?)"). (static)
- Threads: the "ServerThread" app creation step starts thread "GameServer" at startup (client log: `Started thread ...
  (GameServer)` right after `start creation step ServerThread`); its callback 0xe525b0 (ShroudForge
  `threadCallbackRva` 15017392) calls 0xe61030, which calls the GameServer update 0xe5f990 and, on shutdown, the
  teardown 0xe51680. So the server world steps and is destroyed on the GameServer thread, which lives for the whole
  process. The client world steps from the client game update on the main thread (EMF 1.1) and is destroyed there.
  (static; the runtime check logs the thread of each world's first step)
- Rates: EMF measured the hosted server world at 60 Hz (16.6 ms) and the client world following the server's tick.
  (to be measured: `tick-stats.jsonl` lines carry `"world"` on the client)

Session states (strings 0x1d85d20: `Lobby`, `Host_Offline`, `Host_Online`, `Client_Online`; steps `HostOffline`,
`HostOnline`, `JoinOnline`, `JoinPlayers`). The client's logs (`<client>/backup/*.log`) show:
- Hosting (single player with "Friends" session mode): `[Session] ... from 'Lobby' to 'Host_Online'`, then
  `[play] start creation step GameServerCreate`, `GameServerInit` (about 11 s: `[ecss] Programs: 817`, `Initialized
  12,267 template infos`), `GameClientCreate`/`GameClientInit` (`[ecsc] ...`), `GameClientSpawn`.
- Joining: `'Lobby' to 'Client_Online'`; GameServerCreate/Init print their names and do nothing (no `[ecss]` lines):
  no server world in the process.
- Leaving: `[play] start destruction step GameClientSpawn ... GameClientCreate` (client world gone, the server sends the
  final client save), then `destruction step GameServerInit`, `GameServerCreate` (server world gone), then
  `'Host_Online' to 'Lobby'`.
Kiln derives the session from the worlds: server world alive = HOST, else client world alive = REMOTE, else NONE.

## Local player
- `LocalPlayerData` is a client-world singleton (EMF 1.5; string 0x152b740, registered from 0x3a5fd0).
- isLocalPlayer 0x3bb660: `39 4A 04 0F 94 C0 C3` = `*(u32*)(lpd+4) == id`, 24 callers (client programs), padded by
  int3 on both sides. `client.json`: `CC 39 4A {client.local_player.entity:d8} 0F 94 C0 C3 CC` (unique; without the
  padding a second hit at 0x13ca2d1). Entity ids are shared by the client and server worlds on a host (EMF).

## Services in a hosted world (audit and fixes)
Services hook functions that every world runs. In a client those hooks also fire for the client and prediction worlds,
and a second hosted game in the same process gives a new server world (seen at runtime: often at the same addresses).
Each service now resets its per-world state on the server world's `KILN_WORLD_STOPPING` (and, without the destroy hook,
when a new session starts) and binds the next world at its first step. Per service (docs/kiln/services/<svc>.md, "In a
game client"):
- kiln.world: RegisterAllPrograms hook checks the kind and re-registers into each new server world (unchanged).
- kiln.items: own-registration hook checks the kind; per session: accessors and registry re-verified, queued requests
  DROPPED.
- kiln.players: RegisterSingleton captures only kind-0 worlds; per session: LEFT for everyone at STOPPING, singletons and
  validation dropped, the next world validated.
- kiln.time: binds the server world's `g38_daytime::Daytime` / `WeatherSystem` singletons (same objects as the hooks saw
  on the dedicated server: checked in the lab); ignores another world's Daytime; weather ported to the client.
- kiln.chat, kiln.settings: drop the GameServer / instance (settings also the world's original values) at STOPPING.
  kiln.settings on a client: no server config (`save()` refuses with a message).
- kiln.saves: client save folders (Steam cloud / local, by slot storage), read only; staged restores refused on a client;
  per session: state NONE, the next load reported again.
- kiln.spawn: world key from kiln.saves on a client; sidecar saved at STOPPING, reopened per session.

## Runtime
Two launches through Steam (`steam://rungameid/1203620`, GE-Proton11-11, an existing launch option), Kiln
deployed with `tools/client/client.sh deploy --real --policy any --probe`. kiln.ui and kiln.net were left out. 
- Boot: `side: client (pdb enshrouded.pdb)`, `sigdb: 185/187 symbols, 299/300 constants resolved in 516 ms` (only
  time/WeatherUpdate + weather.mode), `UNVERIFIED (policy any) [client]`, `SimStep hooked`, `WorldDestroy hooked`, every
  service DLL loaded, `.NET up in 36 ms`, boot complete 0.7 s after start. The SteamStub ran normally after the gate.
- Main menu: no world steps, nothing ticks (kiln.log silent, `tick-stats.jsonl` empty), the game is responsive.
- Hosting (new world, `world2.ksd`, slot 0x0103; Host_Online in launch 1, Host_Offline in launch 2):
  - The server world starts first, on thread 692/688 (GameServer), during GameServerInit, at 24.7 steps/s while
    loading, then 60.0.
  - The prediction and client worlds start about 4.5 s later, on thread 392/388 (the main thread), at 60.0
    (prediction 80-90).
  - `client: LocalPlayerData ... found`, `local player entity 1`. The probe shows the player's position changing as
    the character walks, `players: Alder#1` and 22.5k entities.
  - kiln.world logs `RegisterAllPrograms for a world of kind 2: not the server world` and registers its 4 programs into
    the server world only; its own program runs.
- Leaving: `client world ... stopping`, then `prediction world ... stopping with the client world` (added after
  launch 1, where the prediction world kept a stale pointer), then `server world ... stopping`, 0.5 s apart, matching
  the game's destruction steps. kiln.saves observes the "player left" and "shutdown" saves in between.
- Session 2 in the same process: `server world 0x3006b0bed80 started (session 2)` (same addresses as session 1).
  kiln.world re-registers its programs, local player 1 again, the probe works.
  - Finding: the first step's `clock_delta` jumped (+4294957286), because the clock restarts with a new world. Fixed
    in the core: 0 at a world's first step and never negative.
- Exit: the game's shutdown log is the same as vanilla (`Shutdown 'Steam' done`, last line `Shutdown 'Debug' ...`), no
  crash, the process ends in about 15 s.
- Services, as seen in the logs (read-only run):
  - kiln.saves: its save-folder logic looks for `S:\steamapps\common\Enshrouded\savegame`; the client saves through
    Steam cloud (`header unreadable` each time).
  - kiln.settings: looks for `enshrouded_server.json` in the client folder.
  - kiln.spawn: tracks under `unknown-world`, because no save is found in that folder.
  - kiln.players: saw the session-1 leave only at session 2's first step ("left slot 0 ... [event 2]").
  - kiln.time: Daytime captured once; same address in session 2.

## The camera, health-bar line of sight, and a frozen client (26430625, 2026-11-06)
A hosted creative session froze about two minutes after an alt-tab (the system menu, HudScreen 2, open; the player
standing still). Main thread at 100 % CPU inside the game; the server thread waiting on a lock behind it;
`tick-stats.jsonl`: client and server world steps of 18.4 s each from then on. Evidence: a stack and register dump of
the live process (read-only gdb), the program table, Ghidra decompiles. **[rt] [dis] [dec]**
- **What spins:** `fill_ui_healthbar` (client program, update `0x30bd70`, descriptor `0x1e2b140`). For every entity with
  `NetworkHealth` + `RenderTransform` (enemies, wildlife, minions) within **150 m of the local player's
  `RenderTransform`** (`comiss` against 22500 at `0x30bfab`), it casts a voxel line of sight (`0xe88ee0` → `0x9b2b50`
  → `0x9b2bf0` → the DDA `0xa0f770`, 0.5 m cells, `0x9c4e30` per cell) **from `ClientPlayerInput.data.camera.position`**
  (the local player's, +0x20, a `WorldPosition` in 32.32 fixed point) to the entity + 1.5 m. Nothing bounds the ray's
  length: the camera is assumed to be near the player.
- **The bad value:** the ray in the frozen frame went from the camera (3790.55, **-2147482752**, 1467.67) to an entity at
  (3811.75, 767.16 - 1.5, 1523.25); the player's `RenderTransform` was (3792.98, 846.24, 1469.41). So the camera's x and
  z were normal and its Y was 2^31 m below the player's: **Y = INT64_MIN + (about 850-960 m)**, the signature of a
  float that was out of range or NaN when the game converted it (`cvttss2si` gives 0x8000000000000000) and added it to
  the Y of a position near the player. The DDA then walked about 1.5 billion cells per health bar, every step.
- **Who writes the camera:** `0x3af340` (chunk `0x3af43e`) fills `ClientPlayerInput.camera` from the 3C camera object:
  position and orientation from `0xe98ea0`, distance `+0x14a4`, fovY `+0x20c4`, aspect `+0x20b8`, near/far
  `+0x20bc`/`+0x20c0`. `0xe98ea0` builds the transform as pivot (`+0x1468` WorldPosition) + the offset `+0x148c` rotated
  by the camera basis (`+0x14b0`, `+0x14c0`, `+0x14d0` float4 rows), with negative angle rotations
  `+0x1498/+0x149c/+0x14a0` about rows 1/0/2, − distance × forward, each term converted float → int64 separately.
  Corrected 2026-11 (dev.28 RE) [static]: those rows are not three quaternions; see [client-render.md](client-render.md)
  for the input/render split and the separately verified rendered-FOV path. The pivot comes from `0xec4f60` (camera update, unclamped dt from the step's ns): blended camera pose
  (`0xe85b20`, per component, int64 deltas through float) + a direction × `+0x68` − direction × `+0x217c`; the pose from
  the camera modes (`0xec0b90` → `0xe76340`). `player_camera_transform` (`0x2b7900`) adds the camera shake (`0xec02e0`;
  a glider wobble while `DynamicNetworkLocomotion.state` is 4) to the render camera, not to `ClientPlayerInput`.
  Which float overflowed was not found statically **[hyp]**; no Kiln hook is on this path (the client's Kiln hooks that
  session: kiln.rules' fly gate, cursor flags and the three glider hooks, all no-ops for that player's rules then: flags
  0x1f, sink 1; kiln-ui passes focus messages through and only holds `SetCursorPos`/`ClipCursor` while its own menu is
  open).
- **Why it looked like a freeze on alt-tab:** the camera may have been wrong for a while before; the rays start only
  when a health-bar entity comes within 150 m of the player, and each then costs seconds.
- **Kiln's guards (kiln-rules, client only; `sigdb/symbols/client.d/rules.json`):**
  - `rules.healthbar_guard`: a mid hook on the `call` at `0x30c4af` (`rules/client.HealthbarRay`, scoped to
    `rules/client.Healthbar` = `0x30bd70`; the call target `rules/client.LineOfSight` checked by its prologue; the
    player's slots checked by two patterns: x in xmm14, y in xmm15, z at `[rbp + 0x278]`). A ray longer than 1 km, or
    a non-finite one, is made zero-length (start := end; the DDA returns at once under 1e-20 m: "nothing in the way").
    A replacement point must be finite and in the world: end, start, player, then the origin as a final fallback.
    Normal rays at most 1 km long are unchanged; the camera check only reads game memory.
    A camera outside the world logs once per session at W (both points, the player) and then a count every 30 s; a
    camera inside the world but over 1 km away (a building flight far from the character: FlyAnywhere leaves it
    behind) logs once at I.
  - `rules.camera_check`: read only, a mid hook after the last camera field (`0x3af55f`, `rules/client.CameraInput`;
    the camera transform `0xe98ea0` checked by three patterns that fix the field offsets). A camera outside the world
    (1 km margin) or with non-finite orientation/lens logs once at W: the camera, the player (from the health-bar
    program or, on a host, the server world), the orientation and lens, the last frame times (the time between two
    camera writes) and the session's longest, then the camera object's `+0x50` target, `+0x68`, `+0x6c`, the pivot
    `+0x1468`, the floats `+0x1480..+0x14dc` (offset, angles, distance, orientation basis rows) and `+0x217c`. A camera more
    than 1 km from the player for 120 frames, after it was once near, logs the same once at I.
  The camera's own view stays wrong: they keep the game running and name the source; the overflow itself is the
  game's. A better fix once the source is known: put a camera more than a few km from the player back on it.

## The local input path (building input)

Client 26430625 (`enshrouded.exe` sha256 `5d9ef2f1…`), static: rizin disassembly and a capstone pass over every
`.pdata` function (direct calls, RIP-relative references, displacements), `sigdb/programs/client` for the programs'
access lists, `sigdb/types/client` for the layout. Used by kiln.client's building input
(`sigdb/symbols/client.d/client-input.json`, feature `client.input_observation`;
[docs/kiln/services/client-building-input.md](../kiln/services/client-building-input.md)). Nothing here ran in a game.

- **The client frame** (`0x87a290`, the client game's update; `r13` = the client game, `[r13+0x1d0]` the client world,
  `[r13+0x47d4e0]` its input object):
  1. `0x87a63a` → `0x9d5440(world)`: advances the world's step counter `[world+0xe17e9c]` (the previous value at
     `+0xe17ea0`) and returns {counter, time, changed}.
  2. Only when the counter changed: `0x87a778` → `0x3af340`, the **local input writer** (below).
  3. Only when it changed: `0x87a810` → `0x3a8970`, the **input message** ("[Client] Input Message error %k" right
     after): it returns early when the step is the one its slot last sent (`[slot+0xc]`), else first copies the whole
     `ClientPlayerInputData` (952 bytes) and the admin block out of the component (`0x3a8a80..0x3a8b82`), then builds the
     message (`0x3aba10` compares `createBuildingItemAction.versionData` with the last one sent).
  4. `0x87a8f9` → `0xa1fad0(world)` → `0xa1fae0` → `SimStep` `0xa2c660` → `world/StepPrograms`: the client world's
     programs run for the step, after the message.
  5. `0x87a937` → `0x3ae540`, then (counter changed) `0x87a94d` → `0x3af670`, the action writer: each action stamped
     with `0x9bd990(world)`, e.g. `createBuildingItemAction` at `0x3b0d22..0x3b0d3d` (version, itemId, selectedIndex).
  When `0x1037b60([r13+0x78])` is true (input blocked), `0xeb43e0` clears the device input and step 2 and step 5's
  `0x3ae540` are skipped (`0x3af670` still runs when the counter changed); the message still goes out with the input as
  last written.
- **The writer** `0x3af340`: `rbp` = the input object, `ebx` = its local player's entity (`[rcx+0x65c]`), `r14` = that
  entity's `ClientPlayerInput` (component lookup `0x9b2f20` with the type id `0x9621e4c3` at `0x14152b58c`). It calls the
  input sample `0x3b1e20` (`0x3af3d3`), which reads the version `0x9bd990([rbp+8])` (`0x3b22ad`) and passes it with
  `rcx = r14` to `0x2477d0` (`0x3b2303`); `0x2477d0` stores the whole `digitalInput` word (`0x24780f`,
  `[rsi+0x3a8]`, `rsi = rcx`) and the `mask` bits. Then the camera block (`0x3af47c..0x3af55b`; skipped to `0x3af55f` when
  there is no camera object). `0x3af55f` (`mov rcx,[rbp+0x3da8]`, 7 bytes) is reached on both paths with `rbp`, `rbx`,
  `r14` unchanged; after it only `0xe94470`, `0x3b8410`, `0x1221a90` (none gets `r14`) and the `mask` stores at
  `+0x3a0`. kiln.rules' camera check and kiln.client's observation are links on `0x3af55f`; kiln.render's hook is
  `0x3af578`.
- **The version** `0x9bd990`: `mov eax,[rcx+0xe17e9c]; ret`, the step counter of 1. The execution-view getter
  `0x9bd980` (`mov rax,[rcx]; mov eax,[rax+0x6c]`) has 23 direct callers (`client_cursor` `0x294620` among them), none on
  the input path above, which uses `0x9bd990` only (56 direct calls, 35 of them in `0x3af670`).
- **Who writes the fields:** `cursorInput` (+760): the program `client_cursor` (`0x294620`, stores at
  `0x296036..0x2960b0` from its ray result; `isCursorAttachedToProp` +920 read at `0x295fc2`), in step 4.
  `digitalInput` (+936): `0x2477d0` in step 2 (the other stores at +0x3a8 in `0x3a8970`/`0x3aba10` go to the local
  player slot and the message, not to the component). `0x3ae540` (step 5, every unblocked frame) calls `0x2477d0` on
  the same component too (`0x3ae7f4`), in its other mode (`r12d` 1, step 2's is 0 from `0x3af3c8`): its bit loop sets
  or clears a bit only when `0xe9f780` gives the bit's action that mode, and it gives 0 for all 56, so that call changes
  no bit; only its first branch (`0xea4e40` true, `0x24780f`) clears the whole word, in either mode.
  `createBuildingItemAction` (+500): `0x3af670` in step 5. The client programs that write `ClientPlayerInput`
  (`client_cursor`, `client_cycle_inventory_stock`, `client_player_trigger_parry`, `player_ui`, `lore_reading_data`,
  `stop_dialog_voiceover`) all run in step 4.
- **Who reads them:** on the client, the message (step 3) and the client programs of step 4 (`client_cursor_entity`,
  `player_camera_control`, `fill_ui_healthbar`, `update_screwdriver_mode_vfx`: visuals). The building programs
  (`player_building_place_prop`, `_blueprints`, `_dismantle`, `_undo`) are server programs reading `PlayerInput`,
  filled from the message.
- **So `0x3af55f` is the observation point:** `digitalInput` and the camera are written for the step before it, the
  last writes of `cursorInput`, `createBuildingItemAction` and `buildingStockCycleAction` were a frame earlier (steps 4
  and 5), and the first reader is the message's copy right after it. One visit per changed step, so consecutive visits
  have consecutive versions and a press and its release go out in two messages.
- **Search bounds:** the call graph is direct calls and tail jumps only (conditional tail jumps and indirect calls are
  not followed; `0xa1fad0` → `0xa1fae0` was read by hand). `0x8734a0` (a second caller of `0x3af340`) and
  `0x863cb0` (a second caller of `0x3a8970`) have no code or data reference besides `.pdata` (rel32 scan of `.text`, 64-bit
  and 32-bit address search). Which server program consumes which bit was not traced; the layout and bits are the
  reflected ones.

## The cursor's verdict (building input, since 0.2.0-dev.32.2)

Client 26430625 (`5d9ef2f1…`) and dedicated server 26430253 (`f0d824be…`), static only (capstone over read-only copies;
`sigdb/types/<side>` for the layouts). Used by kiln.client's building input to clear the player's own crosshair verdict
while a mod's placement is pressed (`sigdb/symbols/client.d/client-input.json`, feature `client.cursor_verdict`;
[docs/kiln/services/client-building-input.md](../kiln/services/client-building-input.md#the-players-crosshair-since-020-dev322)).
Checked by `tools/sigport/tests/test_client_cursor_verdict.py` on both executables. Nothing here ran in a game.

- **The words.** `ClientPlayerInputData.cursorInput` (+760) is a `ClientCursorInput`: the two 56-byte transforms, then
  `primaryFlags` (+112) and `secondaryFlags` (+116), each a `keen::ecs::CursorFlags` (`Bitmask32<CursorFlag>`). So the
  record's verdict words are +872 and +876 (the same in the server's reflection).
- **Who writes them on the client:** `client_cursor` (`0x294620`) zeroes its `ClientCursor.primaryFlags`/`secondaryFlags`
  (+0x80/+0x84, `0x2956c3`), judges its ray in `0x2994d0` (the client's own verdict: `1` alone when the ray hits nothing,
  `0x8000` for a cursor that is off (`DisableCursor`) while the player picks a material from the crosshair
  (`UiPlayerInput.materialCrosshairSelection.isSelecting`, copied into its context at `0x2951dd`), `0x8001` while the held
  item is a screwdriver tool (`ItemInfo` flags `+0x5d8` bit 6) and the HUD screen (play `+0x1cd8`) is not 0x21; on a hit
  bits 0 and 15 cleared,
  bit 10 set or cleared through the bit setter `0x29c250` (`0x299b57`: `mov dl, 0xa`; its only caller in the exe) and
  bit 8 added from bit 10 for some items (`0x299b99`)), then runs the server's own flags function on each transform
  (`rules/CursorFlags` `0x29bfb0`, `0x295a8c`/`0x295b10`). In step 4 it copies the transforms and the two words into the
  record: `0x296036..0x2960b0`, the words at `0x29609d` (`mov eax,[rsi+0x80]; mov [r13+0x368],eax`) and `0x2960aa`
  (`[rsi+0x84]` → `[r13+0x36c]`). That copy is the frame before's; Kiln's producer writes between the input writer and
  the message (steps 2 and 3 above), so the message carries Kiln's words, and the copy of the next step 4 puts the
  player's own back.
- **The server's merge** (`server_cursor_no_prediction`: the hosted world's at `0x297840` in the client, the dedicated
  server's at `0x9cbd0`; the same code). `r15` = `PlayerInput` + 0x300 (`0x2979e7` / `0x9cd77`: `fromClient` +8, its
  `cursorInput` +760), set once per entity and restored only in the epilogue. The program zeroes `ServerCursor.primaryFlags`
  (+0xC) and `secondaryFlags` (+0x10) (`0x29893b`/`0x298982`; S `0x9dcbb`/`0x9dd02`), judges the received transforms
  itself with `rules/CursorFlags` (`0x2989f1` with `r9 = r15`, `0x298a63` with `r15+0x38`; S `0x9dd71`/`0x9dde3`), then
  merges: primary `0x298a68..0x298ad9` (S `0x9dde8..0x9de59`), `mov ebx,[r15+0x70]` and, each behind its own test,
  `or [ServerCursor+0xC]` with bit 0 (`InvalidCursorTransform`), 10 (`InvalidSurfaceNormal`), 15 (`DisableCursor`) and 8
  (`AreaOccupied`); secondary `0x298ae0..0x298b51` (S `0x9de60..0x9ded1`), the same four from `[r15+0x74]` into +0x10.
  Those two loads are the program's only reads of the received words. A building program runs its action only when the
  flags are 0 (rules.md 2.1).
- **What the server judges itself** (`rules/CursorFlags` `0x29bfb0`, S `0x9fb20`): its main checks (`0x29ad70`, S
  `0x9e850`: `and [flags], 0xfffc9581` at the entry, then only ORs: zone, fog, reach (`0x292790`, bit 3), inhibitor zones,
  altar and water limits, enemies, the voxel material, unlocks, permission, the tame limit, water, the save and factory
  budgets, and `AreaOccupied` at several places), bit 0 from the actor state (`0x29c074`, S `0x9fbe4`), bit 12 (materials)
  and bit 8 from a collider query over the transform (`0x29c1f1` → `0x9a5510`, then `or [rbx],0x100` at `0x29c1fc`; S
  `0x9fd61`/`0x9fd6c`). Neither function ever sets bit 10 or bit 15. So of the four merged bits, the server checks
  occupancy and the actor itself, bit 15 is the player's cursor mode, and the surface normal is the client's check alone.
- **What Kiln does with it:** while a mod's request writes its transform, the producer clears the merged bits of both
  words (`client_building_input.cpp`, `Layout::verdict`): bits 0, 8, 10 and 15 on 26430625; client 27054636 split
  `NoPermission` in two, so its server merges `DisableCursor` 16. The probes `@client/CursorVerdictCopy` (the copy above,
  capturing `client/cpi.cursor_flags`) and `@client/HostedCursorMerge` (both merge blocks, which match the dedicated
  server's merge too; it captures the three `bt` bits as `client/verdict.merge_normal`, `merge_disable` and
  `merge_occupied`, each from both words) make the feature; a build whose server takes another word does not match. At
  the first request kiln.client checks the merged bits against the build's own `CursorFlag` names (kiln.types:
  `InvalidCursorTransform`, `AreaOccupied`, `InvalidSurfaceNormal`, `DisableCursor`); if they differ, a mod's placement
  keeps the player's verdict (0.2.0-dev.32.5).

## The gameplay crosshair trace (kiln.client.crosshair, 26430625, 2026-11-25)
What the stock cursor and HUD see under the screen's centre, for `kiln.client.crosshair`
([services/client-crosshair.md](../kiln/services/client-crosshair.md)). Static only (python capstone on a read-only copy
of `enshrouded.exe` 26430625, `5d9ef2f1…`; the sigdb feature `client.crosshair_trace`,
`sigdb/symbols/client.d/client-crosshair.json`; checked by `tools/sigport/tests/test_client_crosshair.py`). Not yet
observed in a running client. XHL's reference (*Enshrouded game interfaces used by XHL Kiln mods*, 2026-11-24, "Scene
hit under the gameplay cursor") names the same two functions and result fields; every claim below was re-derived from
the binary, and where it differs it says so.

- **The program:** `client_cursor`, a client-world program (`interval 1`, writes `ClientCursor` and
  `ClientPlayerInput`; `sigdb/programs/client/5d9ef2f1…`), body `0x294620` (its registration row at `0x1df8400`:
  name pointer to `"client_cursor"`, length 13, then the function `0x140294620`). The call site's unwind chunk
  `0x29466f..0x296372` chains back to `0x294620`. It runs in the client step's program phase (step 4 of "The local
  input path" above), every step it does not skip the local player for.
- **The trace:** `0x28caa0`. A rel32 scan of `.text` finds exactly one call or tail jump to it: `0x295608` in
  `client_cursor`. Arguments: `rcx` = the result, `lea rcx, [rbp + 0xa90]` (112 bytes; the next local starts at
  `rbp + 0xb00`); `rdx` = the camera context `[rbp + 0x3f0]` (the local camera: i64 32.32 position at `+0x640..+0x650`,
  quaternion at `+0x658..+0x664`, a start offset along the forward axis at `+0x678`); `r8` = the 104-byte descriptor
  at `[rbp - 0x80]` (held item pointer at `+0x60`, query kind byte `+3`, collider mask `+8`, flags `+0xc`). The next call
  (`0x295626`, the terrain query `0x2905c0`) takes the same descriptor and the result as `r9`.
- **The ray:** from the camera position moved `[ctx + 0x678]` metres along the camera's forward axis (the rotated
  `-Z`, computed from the quaternion in the prologue), so it starts on that axis, not at the eye; length = the held
  item's reach `[item + 0x3ac]` (XHL: `ItemInfo.equipment` `+0x104` → `EquipmentSetup.maxDistance` `+0x2a8`; this
  repo's reflection dump has no `ItemInfo`, so that split is XHL's) with `maxss 7.0`, `minss 31.0`
  (`0x28cdd0..0x28cdfd`; no item: 7 m). A degenerate rotation (all forward components within 1e-5 of 0) writes status
  `0x15` and returns (`0x28cbd9`). Positions become float metres by `cvtsi2ss` and `* 2^-32`.
- **The scene query:** descriptor kind 5 goes to `0x9a5510`, every other kind to `0xa0e090` (`0x28d01c`), which picks
  the physics world (`[rdx + 0x1a0]` → `0xa0e0e0`) or the collider grid (`0xa0cf80`). Both fill rows of 104 bytes
  (`0x68`; inline capacity 64 at `[rbp + 0x98]` in the trace's frame) and sort them by the float at row `+0x5c`
  ascending (`0x9549b0`: `comiss` on `+0x5c`). Row writers: the voxel leaf `0xa08260` writes `+0x0c` position, `+0x18`
  normal (copy at `+0x30`), `+0x58` the linear distance, `+0x5c` the **squared** distance from the ray start
  (`0xa08485..0xa08499`), `+0x04` = 0 (no entity), `+0x64` the voxel material byte and `+0x65` = 1; the physics path
  `0xa0e23f..0xa0e356` writes `+0x04` from the body record's `+0x6c` (the same field is compared with the descriptor's
  ignore id and, with flag `0x40`, against ids 1..1023: an **entity id**), `+0x5c` = (t·length)², `+0x64` from the
  record's `+0x74` when not 0; `0xa07dc0` and `0xa05640` write the same `+0x0c/+0x18/+0x58/+0x5c` fields.
- **The result** (`r14` in the trace, written at `0x28d0ba..0x28d22e`): the nearest row is copied out of the list
  (`client/CrosshairTraceRows`) and stored (`client/CrosshairTraceResult`; one strategy per build shape, below):

  | Result | From | Meaning |
  |---|---|---|
  | `+0x00` u8 | 0 | status: 0 hit; `0x1f` (31) no row (`0x28d084`, every field zeroed first); `0x15` (21) no camera direction |
  | `+0x08` f32[3] | row `+0x0c` | hit position, world metres, moved 1 cm: when row `+0x40` has flag `0x10` and the held item's byte `+0x1b1` is set, p -= 0.01·n, 1 cm against the row's surface normal (into the surface; `0x28d153..0x28d18f`, the constant 0.01 at `0x1413d111c`, `subss`); else p -= 0.01·forward, 1 cm back along the ray (`0x28d1a2..0x28d1da`) |
  | `+0x14` f32[3] | row `+0x18` | surface normal |
  | `+0x20..+0x57` | row `+0x24..+0x5b` | the rest of the row (unused by Kiln) |
  | `+0x58` f32 | row `+0x5c` | squared distance (again) |
  | `+0x60` u8, `+0x61` u8 | row `+0x64`, `+0x65` | voxel material id, and its "set" flag |
  | `+0x64` u32 | row `+0x04` | entity id. In the `0x10`/`+0x1b1` branch with two or more rows it is the **second** row's `+0x04` (`mov eax,[rdx+0x6c]` at `0x28d19a`, 0x68 + 4) while position, normal and distances stay the first row's |
  | `+0x68` f32 | row `+0x5c` | squared distance from the ray start (`xmm6` lane 3) |

  **Client 27054636** (trace `0x28ed30`, result `[rbp + 0xb00]` in `client_cursor`, observation `0x297d88`): the result
  is 104 bytes. The trace walks the rows (`r9` = row + `0x0c`, stride `0x68`) and keeps the first row of the best kind
  (row `+0x40` against two bit sets) for the position block, and the first row with an entity of the best kind for
  `+0x64`; it stores `+0x00..+0x68` as above (`0x28f53b..0x28f56d`) and nothing at `+0x68` (the miss writes a dword at
  `+0x64` where 26430625 wrote a qword). The row producer (`0xa14bf0`, same code as `0xa0e0e0`) still writes row `+0x5c`
  = (t·length)². Kiln reads the squared distance at `+0x58` on both builds (`client/crosshair.distance`, captured from
  the block's store); the reach is the held item's `ItemInfo.equipment.maxDistance` (`+0x3b0` on this build) over a
  bonus, clamped to 7..31 m as before.

  XHL's "status `+0x00`, material `+0x60`/`+0x61`, entity `+0x64`, distance squared `+0x68`" matches; the position at
  `+0x08` and the normal at `+0x14` are not in XHL's text and were derived here.
- **Where Kiln reads it:** `0x29560d`, the instruction after the call: `lea r9, [rbp + 0xa90]` (7 bytes, no
  rip-relative operand, relocatable by a mid hook). The result is complete there and nothing has read it yet; `rbp` is
  `client_cursor`'s frame (nonvolatile across the call). A thread returning from the trace returns to the instruction's
  start, which is outside the bytes a detour replaces. XHL calls the trace itself with a private descriptor (31 m reach,
  extra collider bits); Kiln does not call it and does not change the descriptor, so the sample is exactly what the game
  computed for the stock cursor that step.
- **Not verified without a live game:** that `client_cursor` runs the trace every step in every state (it returns early
  when `0x9c2780` or the per-entity check `0x3bb740` says no: `0x294669`, `0x294744`); which thread runs it (the
  client step's program phase may use job threads; the copy is lock-free for that reason); the entity semantics of row
  `+0x04` for every collider kind (from the physics row writer and XHL's use); whether the material flag is ever set
  for a non-voxel collider in practice.

## The building cursor's query (kiln.client.build_cursor, since 0.2.0-dev.32.16)
Where the building cursor's hit comes from, for `kiln.client.build_cursor`
([services/client-build-cursor.md](../kiln/services/client-build-cursor.md)). Static only (python capstone on read-only
copies of clients 26430625, 27054636, 27063612, 27093864 and 27234833, with the sigdb feature `client.build_cursor_query`,
`sigdb/symbols/client.d/client-build-cursor.json`; checked by `tools/sigport/tests/test_client_build_cursor.py` on each).
Not yet observed in a running client.

- **The query:** right after the gameplay crosshair trace (above), `client_cursor` calls its cursor query
  (`client/CursorQuery`: `0x2905c0` on 26430625, `0x292a60` on 27054636 and 27063612, `0x292b90` on 27093864 and
  `0x292c80` on 27234833, the "terrain query" in the trace notes) with `rcx` pointing to a result in its own frame
  (`lea rcx, [rbp + 0x350]` on 26430625,
  `[rbp + 0x390]` on the later clients: `client/cursorq.result`), `rdx` = the camera context, `r8` = the trace's
  descriptor and `r9` = the trace's result. One call site on each build.
- **The result** is an optional hit, the same layout on every reviewed client:

  | Result | Meaning |
  |---|---|
  | `+0x00` i64[3] | the position, world metres in 32.32 fixed point (x, y up, z): a `WorldPosition` |
  | `+0x18` f32[3] | the surface normal (`client/cursorq.normal`) |
  | `+0x24` u8 | the hovered voxel material (`client/cursorq.material_at` - result) |
  | `+0x28` u8 | set: 1 for a hit (`client/cursorq.valid`) |

  The query's hit store (`client/CursorQueryHit`, `rbx` = the result) writes 16 bytes at `+0`, 16 at `+0x10`, 8 at
  `+0x20`, then the set byte; the miss leaves the set byte 0.
- **What reads it:** `client_cursor` copies the material into `ClientPlayerInputData.cursorInput.hoveredVoxelMaterialId`
  behind the set byte (`client/CursorQueryMaterial`, both read as frame offsets: `client/cursorq.valid_at`,
  `client/cursorq.material_at`). The cursor transform builder (`@client/CursorTransform.hit`, called twice: the primary
  and the secondary transform) takes the result as a stack argument: no set byte, no transform; then the normal (a normal
  near zero in every axis is no transform either), then the position. Its transforms and flags make `ClientCursor`, and
  so the ghost and `cursorInput`, which the server judges again (`server_cursor_no_prediction`: reach, zones, occupied
  space, permissions).
- **Where Kiln writes:** the instruction after the query's call (`client/CursorQueryObserved`: `0x29562b` on 26430625,
  `0x297da6` on 27054636 and 27063612, `0x297ed6` on 27093864 and `0x297fc6` on 27234833). The instruction is
  `mov rcx, [rbp + disp32]`, 7 bytes, with no rip-relative operand or branch into it (relocatable by a mid hook).
  The result is complete there and nothing has read it yet. `rbp` is `client_cursor`'s frame (nonvolatile across
  the call). After checking the original hit, Kiln clears the set byte before replacing a target's fields.
  It sets the byte to 1 only after the position, normal and material are complete and the session is still
  active. A fault partway through leaves a miss, so a moved target cannot inherit soil from the old hit.
- **Hovered material.** Previously Kiln always wrote 0 (and in 0.2.0-dev.32.38 added an explicit material override while
  keeping moved targets without an explicit byte at 0), so a seedling snapped with `SetTarget` on farm soil failed
  `AltarCursorMain`'s `allowedVoxels` check (`0x800`, `TerrainMaterialUnsuited`). The session carries an optional
  explicit material in the same seqlock snapshot as the position and normal: an explicit byte always wins (including 0
  for none). Without an explicit byte, Kiln first checks the current frame's valid hit for an exact 32.32 position
  match (preserving the game's byte without reading voxels). Since 0.2.0-dev.33.1, for a moved target (or miss), Kiln reads a tiny box (at
  most 4x4x4 cells on the stack, zero heap allocations) from the live client world's `ecs::VoxelGrid` interface
  (`build.read`, verified on all reviewed clients; `GameClient` populates `ecs::VoxelGrid + build/grid.interface` via
  `build/SetVoxelInterface` with the same `build/VoxelGridRead` and `build/VoxelGridReady` slots as `GameServer`, both
  acquiring the engine's own reader locks on `VoxelWorld` and its store). Tile residency is checked first via
  `build/VoxelGridReady` so unloaded tiles never trigger streaming. Probing along `-normal` returns the first occupied
  terrain voxel (`1..127`, fill `>= 9` matching `queries/VoxelRay`'s thin-terrain filter), stops with 0 on an occupied
  building block (`128..255`), and falls back to 0 for air, props above terrain, unloaded tiles, out-of-bounds targets,
  or builds without `build.read`. Unlike `queries/VoxelRay`, this path never mutates the realm cell cache, so it is
  safe to call from `client_cursor` on both hosted worlds and remote clients. The voxel ray in `kiln.queries` remains
  available on the server tick (low byte of the [raw voxel](queries.md#the-ray) at hit +0x10; the separate 32-bit
  material at +0x0c was `0x2f2607aa` in a natural ground sample).
- **Not verified without a live game:** how the ghost and the game's own verdicts ("too far", "not enough free
  space", surface angle, terrain material) look for a target in the air; what the server answers to a target past the
  player's reach without a Kiln.Rules waiver (it is the server's ordinary rule); whether a terrain tool that also reads
  the cursor acts at the target (the hammer, props and placeables are the intended users).
