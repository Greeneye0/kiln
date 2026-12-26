# Networking: transport, session channels, and Kiln's mod channel

Builds: dedicated server svn 1285601 (`enshrouded_server.exe` sha256 `c5c9fe50…`, also checked on 1273043), client
Steam build 26404966 (`enshrouded.exe` sha256 `ce6fdba6…`). Static analysis only (python capstone + `.pdata` bounds,
Ghidra 12.1.2 headless decompilation without auto-analysis, reflection data in `.rdata`), then checked at runtime with the real client (build 1285601, GE-Proton) hosting a world and joining the lab dedicated server (see
"Runtime" at the end). RVAs: server / client. Definitions: `sigdb/symbols/server.d/net.json`,
`sigdb/symbols/client.d/net.json`. Service: `native/services/net` (`kiln.net`), managed `Kiln.Network`.

## Summary

| Question | Answer | How sure |
|---|---|---|
| Transport | Steam Networking Sockets (`SteamNetworkingSockets013`, connection lanes, poll groups) under the game's own **session layer** (machines, players, acks, reliability, fragmentation, congestion control, packet authentication). A plain UDP socket exists for the dedicated server's query/ping port. | High (imports, interface strings, log strings) |
| Message dispatch | Per connection ("machine") and per player the session has one **message socket per game channel**, 25 game channels (0..24). The GameServer and the GameClient read every channel's socket each frame and `switch` on the channel. | High (code, both exes) |
| Chat | player channel 19 client → server (`ChatMessageClientMessage`), machine channel 19 server → client (`ChatMessageServerMessage`) | High |
| ECS replication | machine channels 4/5/6 (EcsClient / EcsPrediction / EcsSnapping) | High for the channels, Medium for the names |
| A free channel | **game channel 12**: configured "reliable + large messages" (mode 3, max 8 KiB per message), sockets exist on both sides for every connection, and **no vanilla code reads it**: the server's machine handler warns "invalid machine message" and drops, the client's machine loop has no case for it (silently freed). | High (static; Kiln frames cross it both ways at runtime) |
| Chat while `enableTextChat: false` | The server's chat receive path has no gate (docs/re/chat.md); the client refuses to send typed lines (`GameClient+0x4672A2`). Irrelevant for Kiln: the mod channel does not use chat. | High |
| Kiln's channel | **In-band on game channel 12** (machine sockets, both directions), using the game's own session functions to read, allocate, commit and free messages. No extra port, authenticated and encrypted by the game session, reliable. | Design |

## Session layer (shared code in both exes)

Strings `[session] …` (`Packet from %k has failed authentication`, `Congestion detected for machine %k`, `Received
message for channel with no registered socket. ComposedChannelID: %i`, `Requested message size(%u) exceeds the absolute
maximum message size(%u) for game channel %u`, `channel %u tried to send %u messages in one frame`).

- Session sockets system = `session + 0x4dd0`. Socket create `0x9fc8e0` / client `0xa67f50` (via `0x9fc6a0`):
  `{u8 kind (1 player, 2 machine); s32 channel; u64; u32 a, b, c; u32}`; the composed channel is `game channel + 10`
  (channels 0..9 are the session's own).
- Channel configuration (`*(sys + 0x11b10)`, 0xE8 bytes per composed channel): byte 0 bit 0 → the socket may carry
  large (fragmented) messages. The game fills the 25 game-channel modes in `0x935560` / client `0xe8e330`:
  ```
  channel: 0 1 2 3 4 5 6 7 8 9 10 11 12 13 14 15 16 17 18 19 20 21 22 23 24
  mode:    2 2 2 2 1 1 0 0 0 2  2  2  3  0  0  2  1  3  2  2  2  2  1  1  2
  ```
  Mode 2 = reliable (login, voxel data, chat), 0 = unreliable (input, snapping), bit 0 = large. 12 and 17 are the only
  mode-3 channels; 17 is never read by either side's main loops (the save-game transfer reads it elsewhere).
- Limits (session setup `0x53b3e5`): large messages up to `0x2000` (8192) bytes, `0x4000` with the target's "big"
  flag; otherwise one packet (MTU minus headers). At most 512 messages per socket per frame. A socket may have a
  bandwidth budget: allocation then fails with code 2 until the next frame ("reserved more bandwidth than it used").
- Message API (the four functions Kiln calls; `res` layouts from the callers):
  | Function | Server | Client | Use |
  |---|---|---|---|
  | `SessionRead(res*0x28, session, socket)` | `0xa03230` | `0xa6f2a0` | next received message: `res+0` status (0 = got one, 0x12 = no socket, 0x1f = no machine), `res+8` handle, `res+0x18` data, `res+0x20` size |
  | `SessionFree(session, &res+8)` | `0x9fa460` | `0xa65c60` | release a read message |
  | `SessionAlloc(res*0x38, session, socket, spec*)` | `0xa033c0` | `0xa6f430` | `spec {u64 min, u64 max, u8 explicit}` (explicit 0 = the socket's maximum); `res+0` status, `res+8` handle, `res+0x20` u32 final size (set before commit), `res+0x28` buffer, `res+0x30` capacity |
  | `SessionCommit(session, &res+8)` / `SessionAbort` | `0x9fa4c0` / `0x9ff3d0` | `0xa65cc0` / `0xa6ae50` | send / drop an allocated message |
  The game's writers round the final size up to 4 bytes (bit writers flush 32-bit words); Kiln frames carry their own
  length.

## Server side (dedicated server)

- `GameServer+0x30` = the game's socket set: `[0]` session, `[2]` player table (0x20-byte entries, `handle & 0x3F`,
  `+0` handle, `+0x10` `Socket*[25]`; ServerReceive's player loop reads it with `and r8d,0x3f; shl r8,5; add r8,[set+0x10];
  cmp [r8],edi; …; mov r8,[r8+0x10]`, where sigdb captures all four: `@repl/ServerReceiveFn.players`, `repl/players.*`),
  `[5]` (+0x28) machine table (0x20-byte entries, `peer & 0x7F`: `+0` handle, `+0x10` `Socket*[25]`, `+0x18` count).
- `GameServer+0x16A0`: 17 machine slots `{u32 peer handle; u8 flags}` (flag bit 0 = logged in; ChatSend's loop).
- `ServerReceive(GameServer)` `0x7bdb20` (the GameServer frame's receive step, tick thread, before the sim step):
  1. `SyncSockets(*(gs+0x30))` `0x7bd3c0`: for each new machine and player, creates sockets for channels 0..24 except
     14.
  2. Machine loop: for each machine, channels 0..24 except 14 and 17: `SessionRead` until empty, `switch (channel)`,
     `SessionFree`. Handlers: 0 login, 4/5/6 ECS, 13, 15, 16, 20, 22. Every other channel (1-3, 7-12, 18, 19, 21, 23,
     24): `[server] Received invalid machine message on channel '%s'.` (warning) and drop.
  3. Player loop, same scheme: handlers 7, 8 (input), 9 (save game), 10 (knowledge), 11, 19 (chat → ChatLogAdd), 23;
     others warn "invalid player message".
- Kick primitive: `SendLoginResult(GameServer, peer, reason)` `0x7b6020` writes a failed `GameMessageLoginResult` on
  the machine's login channel (channel 0); the player update calls it for failed records. Reasons
  (`keen::GameMessageLoginErrors`): 0 Authentication, 1 Version, 2 Full, 3 Shutdown, 4 SaveDataIssue, 5 Generic.

## Client side

- `GameClient+0x180` = the client's socket set: `[0]` session, `[3]` (+0x18) `Socket*[25]` toward the server machine
  (created for every channel except 14 when the connection is set up, `0x84541b`), `[6]` (+0x30) the local player's
  sockets (`0x872d90`, called at the start of the receive step).
- `ClientReceive(GameClient)` `0x874df0` (main thread, GameClient update): machine loop over channels 0..24 except 14
  and 17: handlers 0 login result, 1 ServerInfo (copies `CommunicationSetup` to `+0x4672A0..A2`), 2/3 voxel, 4/5/6 ECS,
  15, 16, 18, 19 chat, 20, 22; **no case for 8-13, 21, 23, 24** (the message is freed, nothing logged). Player loop:
  handlers 7, 9, 10, 11, 21, 23, 24; others warn "invalid player message".
- Hosted worlds: the client exe contains the same GameServer code (`ServerReceive` `0xe61540`, `SyncSockets`
  `0xe60de0`, `SendLoginResult` `0xe5a030`), the GameServer register is r15 there.

## Composed channel ids, acks, the packet pool and the server's stop (server f0d824be, svn 1287369)
Read for the hung stop of 2026-11-25 (dev31 out/server-stop-hang). **[static]**: read in the code, not run;
**[log]**: the live server's own log of that stop.

- **Composed channel id** **[static]**: the socket lookup `0xa021c0(session, id)` takes `x = id - 10`,
  `owner = x / N`, `channel = x % N` with `N = [session+0x11b20]` (the game channel count from the session config
  `+0x50`, set in `0x9fcfc0`; 25 game channels). `owner` 0..32 and 33..65 are two banks of 33 (socket lists +0x1a0 /
  +0x1b8 of a player, +0x368 / +0x380 of a machine): within a bank 0..15 = player index (`session+0x2b40 + i*0x1d8`),
  16..32 = machine index (`session+0x48d8 + m*0xb68`). So `id = 10 + owner*25 + game channel`; ids 0..9 are the
  session's own. Examples: 871 = bank 2, player 1, game channel 11; 846 = bank 2, player 0, channel 11; 1297 = bank 2,
  machine 2, channel 12 (Kiln's); 1289 = machine 2, channel 4 (EcsClient). "Received message for channel with no
  registered socket. ComposedChannelID: %i" (`0xa06a17`) is logged when the lookup finds no socket (the GameServer's
  sockets are gone); the message is then not processed and its packet is not acknowledged, so the sender's session
  sends it again.
- **Acks** **[static]**: after a received packet's messages (`0xa058e0`), a reliable packet's id is appended to the
  machine's ack list (`machine+0x398`: data, size, capacity, a grow call). "Could not store acknowledge of packet id:
  %u (out of memory)." (`0xa061e4`) = that list could not grow: acks wait there until a packet to that machine can
  carry them. Without a machine: the same line without "(out of memory)".
- **Packet pool** **[static]**: the online layer's fixed pool (`online+0x38`, packets of at most 1500 bytes,
  `0x9cb760`) is shared by every connection: the session's sends (`0x9cb6d0`, status 0x27 when empty) and Steam
  receives (`0x9e2906`). "Could not allocate network packet, because packet pool is out of memory!" = it is empty; no
  connection can send then, so no ack leaves for anyone.
- **The GameServer's Shutdown state** **[static]** (`0x7b9060`): the first step marks each player record (16 at
  `gs+0x1e0`, 0x148 each) for its final save (state 4) and asks for the world save (`0x7b9390`, when no save runs);
  later steps wait while a world save runs, then while any record is still in use, at most 10 s (`0x2540be400` ns):
  "[server] Shutdown Timeout". Destroying a record whose save2 state is still 1-3 logs "[server] Destroying a Player
  that requested a save game is BAD!" (`0x7ad8b3`). The game's own path; Kiln.Saves is not in it.
- **After the GameServer's Invalid** **[static]**: the GameServer thread's flow step CreateServer (`0x53cf7f`) polls
  the session's state snapshot (`0xa024b0`), queues the session's leave (`0xa0c0d0`: a command into
  `session+0x78c8`) and waits until the session has left Host_Online, calling the session update (`0xa120e0`, which
  prints the "Session / Machines" block every 30 s) meanwhile. A normal stop goes on 50 ms later with "[Session]
  started transition from 'Host_Online' to 'Lobby'", "[online] Removing all peers" and the app's destruction steps.
- **The hung stop** **[log]**: one player's connection (machine 2) went bad (ping 999 ms, 2,191 packets lost, "Could
  not prune enough replication states for player 1"); its ack list filled (03:47:50), then player 0's, then the packet
  pool ran dry (03:47:58); the online layer ended both peers ("Session failed for peer ... with error 1000") with no
  "[session] Remove player from session" after it, unlike every earlier timeout in the same log. Ctrl+C 1 s later: 10 s
  Shutdown Timeout, the GameServer destroyed, then no session transition at all; the session kept both machines and
  kept rejecting both clients' resent packets (ids 846, 871, 1264, 1289, 1272, 1297: 86 of the 6,566 were Kiln's
  channel 12) for two minutes, until the process was killed. **[inferred]** The session waits on the two machines the
  online layer dropped while the pool was empty: the leave transition did not start. Not run.

## The receive livelock (server d6037fd6 = 27054986, also f0d824be; 2026-12-01) **[static] [log]**
Read for the owner's server stall of 2026-12-01 (dev32 out/server-stall/REPORT.md). Addresses d6037fd6 / f0d824be.

- **The packet pool** **[static]**: the online object (`net/provider.online` = +8 of the session's provider wrapper,
  itself at session + `net/session.provider` = +0x10) holds a fixed pool at online + 0x38 (`net/online.pool`), made at
  `0x9df9ed` / `0x9cddbd` with a 0x2fc000-byte buffer of 0x5f8-byte elements: **2048 packets of 1500 bytes** plus a
  28-byte header. The engine's pool (`net/PoolAlloc` `0x549580` / `0x545a00`): +0x10 free list, +0x18 u32 in use,
  +0x1c u32 peak, +0x20 u64 allocations, +0x28 u32 capacity, +0x2c u32 stride, +0x30 u32 next unused. One allocation
  function, `net/PacketPoolAlloc` (`0x9dd390` / `0x9cb760`, lock at online + 8), serves both users and logs "[online]
  Could not allocate network packet, because packet pool is out of memory!" when it is empty:
  - the session's sends (`0xa1ba80`: `net/OnlineAllocPacket` `0x9dd300`; a failure there logs "[session]
    allocateNetworkPacket in online provider failed!");
  - the provider's receive thread (`0x9f44f0`): one packet per Steam message (ISteamNetworkingMessages
    ReceiveMessagesOnChannel, vtable +0xd8), pushed onto the provider's receive queue (lock +0x1f78, head +0x1fa8,
    tail +0x1fb0, event +0x1f68). On an empty pool the message is dropped with only the pool line.
- **The session thread's receive step** `net/SessionReceiveLoop` `0xa232b0` / `0xa116a0` (session in r15): takes the
  provider's next packet without waiting (`0xa05fb0` -> provider vtable +0xf8, timeout 0), handles each sub-packet
  (`0xa174f0`: acks, messages into sockets), frees the packet (`0x9e3680`) and loops; it returns only when no packet
  waits (`jne` to its epilogue `0xa23541`). The session thread's tick (`0xa22a20`, end) calls it and only then the
  command and send step `0xa23660` (acks, the world, kicks: `0xa1bc90`). **There is no bound and no time budget**:
  when packets come in at least as fast as the thread handles them, it never returns and the session never sends.
- **The ack list** **[static]**: machine + 0x398 is reset to a fixed array of 255 entries with no grow function
  (`0xa09a02`: reserve 0xff, then the grow member set to 0). "Could not store acknowledge of packet id: %u (out of
  memory)." (`0xa17df4`) = 255 of that machine's reliable packets came in while the session built nothing to that
  machine (~4 s at a client's 60/s). Each such packet logs a line.
- **The stats block** is printed from the GameServer thread (`0xa23cf0` -> `0xa1f570`, every 30 s) from values the
  session thread's send step updates: while the session thread is stuck its machines' numbers stand still.
- **What it looks like** **[log]** (2026-12-01 18:49 local, session 01:35): a 3.3 s freeze of the whole process
  (host overloaded by builds, load 23-27), kneesocks reconnecting; Felup's ack list full at 01:35:05 and every one of
  his packets after it (14,520 lines, ~60/s for 4.5 min, ids advancing), his replication heap unprunable, his client
  world at 3 steps/s from 18:49 (no server data), kneesocks's new connection never past Steam auth ("Session failed
  ... error 1000"); the pool empty from 01:36:10 (5,030 pool lines, every one from the receive path: no "[session]
  allocateNetworkPacket" line, the session never tried to send); kneesocks's next join handled 24 s late (machine
  added 01:37:27 for a peer the online layer had dropped at 01:37:03); Felup's stats frozen from 01:35:17. The game
  never recovered: a full pool keeps the queue at 2048 (each freed packet is replaced by a new message), so the loop
  always finds one. Restart only. The hung stop of 2026-11-25 above is the same state.
- **Replication heap** **[static]** (for "Could not prune enough replication states for player %u!", `0x67cc40`):
  each player's replication object keeps its entity states in a 7 MiB heap (player + 0x8da20, made with 0x700000 at
  `0x623e22`, "EntityReplicationStates_%02u_C"); the prune frees cached states round robin until 2 MiB (100 KiB
  with player + 0x8db98 set) are free and logs the line when a whole pass cannot: more than 5 MiB is held by states the
  client has not acknowledged. A symptom of a client that stopped acking (lag, a stalled link), not a cause.
- **Kiln's answer** (dev.32.9, kiln.net): the **receive budget**, two mid hooks on the dedicated server
  (`net/SessionReceiveEntry` `0xa232d2`, `net/SessionReceiveNext` `0xa232f8`, feature `net.receive_budget`): a call
  ends at the top of a turn after 512 packets, or after 25 ms once it handled 64, along the loop's own way out (rip =
  `net/SessionReceiveExit`); no packet is held there (the turn before freed its own). Below either bound nothing
  changes. Re-read for the review on d6037fd6: the take (`0xa05fb0`) and the free (`0x9e3680`) each take and drop
  their own lock (`lock add [+0x10], 0x10000` ... `0x7fff0000`; the pool lock at online + 8 inside the free), so none is
  held at the turn's top; the exit is the same epilogue the mode-0 test (`0xa232ea`) takes two instructions earlier,
  with the same rsp; the caller (`0xa22a20`) ignores the step's return value and calls the send step right after it;
  the session thread (`0xa1b830`) steps at most every 2 ms (`0xa249f0`: 0x1e8480 ns) and waits at most 5 ms
  (0x4c4b40 ns, the clock `0x560ac0` is QPC in ns), and yields instead when a step overran, so after a cut the next
  call starts at once and the rest of the queue waits only for the send step. The session can then send (its acks
  too) while the pool still has free packets, so the clients have no reason to resend and the pool does not fill. It
  frees the loop, **not the pool**: the receive thread takes a packet for every Steam message and drops a message only
  when the pool is empty, so once incoming messages fill the pool every packet the loop frees is taken again before
  the send step allocates (`0xa1ba80`), and those sends fail as before ("[session] allocateNetworkPacket in online
  provider failed!"); the watch then says to restart. Keeping packets back for sends (a cap on the receive thread's
  allocations) would be a hook on the receive thread, not part of the budget. kiln.net installs the budget only on the
  builds its sigdb qualification names (`qualified/net.receive_budget`: f0d824be and d6037fd6); another build keeps
  the game's own step until this is re-read on it. And the **watch**
  (`net.packet_pool`): the pool read once per server frame, the game's trouble lines counted, a kiln.log warning when
  the pool stays full or the ack lines stream, and the `net` section of tick-stats.jsonl. Host tests:
  `native/services/net/tests/health_test.cpp`; definitions and the exact-build check:
  `tools/sigport/tests/test_net_health.py`. Not reproduced with real clients (no client launches).

## The store for received messages (client 26430625 to 27410447) **[static] [log]**

A session keeps messages it received but the main thread has not read yet in a heap of its own. The app's creation step
makes the session once with a config that holds three heap sizes, and the session init (`0xa6f960` on 27410447) makes the
heaps from them in its parent `Game_ClientPermanent` (210 MiB, flags 0: what does not fit goes to the engine's fallback
heap).

| Heap | Config | Client | Dedicated server |
|---|---|---|---|
| `SessionMessageSendAllocator` | +0x18 | 8 MiB | 25 MiB |
| `SessionMessageReceiveAllocator` | +0x20 | **1 MiB** | **50 MiB** |
| `SessionMessageMetaAllocator` | +0x28 | 16 MiB | 25 MiB |

A small message takes its size plus 0x38 bytes. A full heap gives `[session] Drop received message! Out of Memory`
(client `0xa79f30`), the packet stays unacknowledged, and the sender repeats its reliable messages after 0.5 s. Behind it
sit two limits a bigger heap does not move: 4,096 waiting messages per channel (`Failed to store received message on
channel`, the packet is acknowledged) and 64 ticks of world updates. Players' logs: joins that held the main thread for 2
to 7 s filled 1 MiB after 1.2 to 2.8 s (at about 0.75 MiB/s); all of them joined.
With the larger heap the channel limit is the first one met, and there a reliable message is lost for good where the full
heap would have made the sender repeat it. That needs over 4,096 waiting messages on one reliable channel. The game's line does
not name the channel; by the sizes refused in those four joins under 5 % came again as a repeat, some 260 a second at most, so
a reliable channel should stay below it for longer than any wait seen **[guess]**.

kiln.net makes a client's session with 8 MiB (sigdb `net.receive_store`, `native/services/net/receive_store_hook.cpp`): a
function hook on the create (`0xa6f5a0` on 27410447, one caller, the config at r8) that writes the config's +0x20 for the
length of the call and puts it back. Not a patch of the constant: the size is read as the app passes it, so a size another
mod set stays, and the bytes such a mod patches are untouched. Only when it reads exactly 1 MiB, and only while the parent
heap keeps at least 4 MiB after the three heaps (its name, used bytes and capacity: sigdb `net.receive_store_room` and
`build.json`'s TLSF constants; a heap that cannot be read does not stop it). The server's 50 MiB is left alone.

How full the parent is **[log] [dump]**: the session's thread object lies in the session (+0x5178), so the game's own line
`Started thread 0x... (Session)` tells where in the heap the session went: 169.15 to 171.87 MiB from its start in 117
players' logs (95 of them on 27410447), all but 0.1 MiB of it in use (`VoxelDataContentLoader` alone is 150 MiB, made
before). A crash dump of a running game (27234833) has 194.24 of 210 MiB in use in 328 allocations, the session's 25 MiB
among them: about 0.1 MiB is taken after the session. So 38 to 41 MiB are free when the hook runs, and 6 to 9 MiB stay free
with 8 MiB. What does not fit goes to the engine's `Fallback` heap (512 MiB, `GF_Fallback` in the log; its blocks are freed
there too, `0x8c6280`), and the game says so when it ends (`TlsfAllocator '...' used max ... bytes fallback memory`): in none
of the 74 logs that end with the session's destruction. The session is made once per game start and destroyed when the
game ends, never between two worlds (`[app] start creation step Session` once in every log), and its heaps are then given
back to the parent (`0xa719d0`, `0x8c5d10`). It keeps the pool made with the size, not the size elsewhere; the lists of
waiting messages are linked through the messages themselves. A hosted world uses the same session: what its joined players
send is in this store, the host's own messages to its world stay in the send heap (`0xa86fc0`, flag 0x10 at message +0x30).

Switch: `config/network.json` `"receiveStore": false` or `KILN_NET_RECEIVE_STORE=0`. At the game's drop line (or the one for
a part of a large message, `Failed to allocate target message for oversize messsage`) kiln.net says once per world how long
the main thread had stood still and the longest Kiln step in that time. Tests:
`tests/receive_store_test.cpp`, `tests/receive_store_hook_test.cpp`, `tests/receive_store_sigdb_test.py`. Not seen in a
running game.

## Kiln's mod channel (design from the evidence)

- **Channel**: game channel 12 on **machine** sockets in both directions. Channel 12 is the only game channel that
  (a) is reliable and large (mode 3), (b) has sockets for every connection on both sides, (c) has no handler on
  either side and at either level (machine and player). Unused by the game in this build.
- **Server**: a mid-function hook right after `SyncSockets` returns inside `ServerReceive` (`net/SyncReturn`; the
  GameServer is in r13) drains channel 12 of every machine in the 17 slots before the game's loop reads it; since
  0.2.0-dev.32 a second mid hook on the loop's read call takes what came after that drain, so the game never sees a Kiln
  frame (below, "The game's loops read channel 12 too"); frames are delivered in the next Pre (same server frame). Sends: `SessionAlloc` with
  the socket's maximum, copy, set the size, `SessionCommit`, on the tick thread. Peers are machine handles; a peer's
  player comes from the record whose `+0x04` is that handle.
- **Client**: a hook on `ClientReceive` drains channel 12 of the server machine socket (`*(*(gc+0x180)+0x18))[12]`)
  before the game's loop and flushes Kiln's outgoing frames there (main thread, GameClient known to be alive); since
  0.2.0-dev.32 a mid hook on the loop's read call takes what came after that drain (below).
- **Vanilla peers**: a Kiln client on a vanilla server: its HELLO costs one warning line on the server per attempt
  ("invalid machine message on channel"); Kiln stops after 3 attempts and treats the server as vanilla. A vanilla
  client on a Kiln server never sends a HELLO; Kiln never sends it anything on channel 12 (and if it did, the client
  would free it silently).
- **What a vanilla peer does with a channel-12 message** (static, from the code paths):
  - Vanilla **server** (machine loop of `ServerReceive`, case `0x7be062`): one warning per message,
    `[server] Received invalid machine message on channel '<name>'.`, then `SessionFree` and the next read
    (`0x7be0d6 call log; 0x7be0db jmp 0x7be0e4; 0x7be0ef call SessionFree`). No disconnect, no state change, no
    counter. So a Kiln client costs a vanilla server exactly one log line per HELLO attempt (Kiln sends at most 3,
    2 s apart, then treats the server as vanilla and sends nothing more).
  - Vanilla **client** (machine loop of `ClientReceive`): no `case 12` in the jump table, so the message is freed
    without a log line or any effect. A Kiln server never sends on channel 12 to a peer that has not sent a HELLO,
    so vanilla clients on a Kiln server see nothing at all. A refused one gets a REJECT there, which it frees.
  - Both vanilla cases were runtime-unverified when written; with Kiln on both sides the lab server logged no "invalid
    machine message" line at all, so the drain runs before the game's loop. A vanilla client has since joined a Kiln
    server (section "Vanilla clients on a Kiln server").
- **The game's loops read channel 12 too** **[static] [log]** (client 26430625, server 26430253; found 2026-11-30, fixed
  in 0.2.0-dev.32). The drain before the loop was not enough: frames that arrived after it were read and freed by the
  game.
  - The received lists are filled on another thread. `SessionRead` (client `0xa6f380` → `0xa6f430`; server `0xa03220`)
    pops the socket's received list (`socket+0xa8`/`+0xb0`) under a spin lock at `socket+0xa0` (try `0x8b8ad0`, yield
    `0x8bb350`, released with `xchg`) and `lock dec [socket+0x11c]`. The producer (client `0xa75c40`, called from
    `0xa7381f`) appends under the same lock with `lock inc [socket+0x11c]`. So messages land while the main or server
    thread runs the game's loop.
  - Client `ClientReceive` `0x874ed0`: edi = 0..24 (skips 14 at `0x874f36`, 17 at `0x874f3f`); first read
    `0x874f64` = `SessionRead(rcx = &res [rbp-0x30], rdx = session, r8 = sockets[rsi])`; switch at `0x874f89` (u32 RVA
    table `0x876328`): channels 8-13 (12 included) go to `0x875641` = `SessionFree` (`0x87564f`), then the next read
    (`0x87566a`) until empty. No log, no counter.
  - Server `ServerReceive` `0x7bdb20` (a host's copy `0xe61620`): for each machine in the session's list (`rdi`, handle in
    `r9d`), esi = 0..24 with `r14 = esi * 8` (skips 14, 17); one read site `0x7bdc15` (host `0xe61715`) for the first and
    every later read of a channel (`jmp 0x7bdbe0` after each free; next channel `inc esi; add r14, 8` at `0x7be107`).
    Channel 12's case warns `[server] Received invalid machine message on channel 'Debug'.` (12 is the game's
    `Debug` channel: the channel enum's value table at server rva `0x1119460`: `Knowledge` 10, `LogicGraph` 11, `Debug` 12,
    `EcsReset` 13) and frees.
  - Seen: the live server's game logs (26430253) have 82 such warnings across sessions with Kiln clients, mid-session.
    Each one was a Kiln frame from a client lost to the game. The client frees silently; the owner's join of 2026-11-30
    00:00:51 lost every frame of the step that sent the Welcome, after the Welcome: the `kiln:speed` items, the
    `kiln:server-ui` and `kiln:ui-command` hellos. Kiln.Network counted nothing on either side, because the frames
    never reached kiln.net. While the world loads, the loop works the voxel and ECS channels (2-6) first, so the
    window between Kiln's drain and the game's read of channel 12 is long.
  - The fix (0.2.0-dev.32): a mid hook on the loop's read call (`net/ClientMachineRead` `0x874f64`;
    `net/ServerMachineRead` server `0x7bdc15`, host `0xe61715`; the patterns are `@net.client_read` and
    `@net.machine_lookup` anchored on their `E8`, which fixes the registers). For channel 12 (client `rsi == 12`, server
    `r14 == 96`), Kiln reads the socket there (`session_io.h take_at_game_read`: the game's own read and free, same
    thread, same moment) into its inbox and sets `r8 = 0`. With no socket, `SessionRead` answers status `0x12` and the
    loop goes on, so the game never reads channel 12.
  - Order is kept: the drain before the loop takes the older frames and the hook the newer ones, from one FIFO. Frames
    that arrive later wait on the socket for the next drain. Nothing is read twice. Fails soft (features
    `net.client_take`, `net.host_take`, `net.transport_take`): without the hook, the game frees as before.
  - Host test: `native/services/net/tests/machine_loop_test.cpp` (a session thread, TSan). Sites:
    `tools/sigport/tests/test_net_machine_read.py`.
  - The hooked bytes: each site is the 5-byte `E8` call. kiln.hooks writes a 5-byte `E9` over it, or nothing:
    safetyhook's 14-byte fallback (`ff_hook`, no memory near the exe) refuses every IP-relative instruction in the bytes
    it would move, and the `E8` itself is one, so the install fails and the feature's warning line says so. No `rel8`/
    `rel32` branch and no u32 table entry in either exe names a byte inside the 14 after any of the three sites either.
    The handlers change only `r8` (rip, the loop's registers and the flags come back as they were).
  - With `r8 = 0`, the client's loop goes on to the player-level read of the same channel (`0x875680`, the local
    player's sockets at `session+0x30`, a different socket that Kiln never sends on), the server's to the next channel
    (`0x7be107`). The player loops (client `0x8756bd`, server `0x7be205`, host `0xe61c87`) read player-level sockets
    and are not hooked.
  - Other `SessionRead` callers: `0x85afb0` (the client's machine-socket read helper, `0x85afc7`) and its player-level
    twin `0x85afe0` (`0x85b015`), the host's `0xe58860`/`0xe588d0` and the server's `0x7b4710`/`0x7b4780` are never
    called. No `E8`/`E9`, no RIP-relative `lea`/`mov`, no absolute address in the image and no RVA outside `.pdata`
    names them; they are out-of-line copies of the code inlined into the loops above. The pop `0xa6f430` (server
    `0xa032d0`) has `SessionRead` as its only caller. The `0xec9*`/`0xed*` callers read their own objects' sockets
    (session internals), as they did before the fix.
- **Why not chat**: the chat line is ≤ 0x400 bytes of text, lands in the shared inbox (evicting real lines, per-reader
  byte accounting), echoes to every reader unless narrowed, and the client gates sending on `enableTextChat`.
- **Why not a side channel**: an extra UDP/TCP port needs forwarding and its own authentication (Steam session
  tickets); the session channel is already authenticated per connection. Kiln keeps a **lab-only loopback UDP
  transport** (`KILN_NET_LAB_PORT`, policy `any` only) so the protocol above the transport can be tested without a
  client (`tools/nettest`).

## Runtime
Real client (Steam build 26404966 / game build 1285601) under GE-Proton, Kiln on both sides, `modSync: warn` unless
noted:
- **Hosted world** (client exe's own GameServer, register r15): the client's GameClient connects to it; HELLO →
  WELCOME on channel 12 and the NetSample ping/pong (29 ms) work.
- **Remote join** (lab dedicated server on 127.0.0.1:25880): `net: peer 0x81 up (machine slot 1)`, `peer 0x81 is
  player 'Alder' (slot 0, state 1)`; client `net: connected to a server`, `hello #1 ... rc 0`, `first frame from peer
  0xffffffff (336 bytes)`, `server speaks Kiln 0.1.0-dev (policy warn)`; server `Alder (0x81) joined with Kiln
  0.1.0-dev: 2 mod(s), 1 shared channel(s), 3 warning(s)`. NetSample ping/pong 26 ms (the in-menu round trip shows
  13-33 ms). Server log: **no** "invalid machine message" line.
- **Refusal** (`modSync: refuse`, the client lacks net-test): client toast `Refused: This server requires mods you do
  not have: net-test 0.1.0 (missing), channel net-test:echo v1 (missing)`; 1.6 s later the game's login failure
  (reason 1) shows the game's own dialog **"An update of the game is available. You need to download the latest
  version of the game in order to use online features."** — misleading on its own; the Kiln toast carries the real
  reason. Server: `refusing Alder`, `kick peer 0x101 reason 1: login failure sent`, `peer Alder (0x101) left
  (Rejected)`. The client returned to the main menu and could join again.

## Vanilla clients on a Kiln server (client 26430625, server 26430253, svn 1287369)
Marks: **[dump]** read from a crash dump, **[log]** real logs, **[dis]** read in the code, not run.

### The crash
- **Where** **[dump] [dis]**: the client's CreateEntity reader `0x961b90` (server copy `0x5fd6e0`, shared code) looks the
  message's template GUID up in the template map (`R+0x745810`, registry `R=*(W+0xe179c0)`; dev.28 layout
  clarification). A miss leaves `r14` = 0. It then calls
  `0x987910` without a test, which reads `[r14+0x28]`, `TemplateInfo`'s component bitset: `ACCESS_VIOLATION` reading 0x28.
- **The message** (corrected 2026-11, dev.28 RE [static] [lab]): `u32 (serverTick << 3)|kind`, **`u32 seq`**,
  `u32 entity`; create then has `u32 parent`, `GUID[16]`, `u8 0`, `u16 length`, payload. Kind 2=create, 3=update.
  The first word is **tick, not sequence**; the following u32 is the acked message sequence. Written at `0x62c886`
  in `0x62c2e0`; see the current replication section below for updates, baselines and destroy lists.
- **Which entity** **[dump] [log]**: `xmm6` still holds the GUID at the fault, the reader's frame holds the entity.
  | Dump | GUID | What it is | Entity | Lab log |
  |---|---|---|---|---|
  | a crash dump (a character) | `299d68c5-10b9-4af9-91e0-194b308ee461` | `Kiln_NpcSample_Tobin` (npcsample.json) | 0x48a = 1162 | `NPC npcsample:tobin is entity 1162` |
  | a crash dump (new character) | `5b58f8ff-edf9-50b5-9e06-2a93ac0b1b64` | uuid5(Kiln ns, `quests-sample:marker:ember_errand.meet`), `Kiln_Marker_quests-sample_ember_errand_meet` | 0x1c5a = 7258 | `spawned Kiln_Marker_quests-sample_ember_errand_meet as entity 7258` |

  So any live entity of a Kiln-added template that reaches a client without it crashes that client. Kiln gear isn't
  needed. Which one comes first depends on the world and the join.
- **Third dump**, `enshrouded_20261105_181614`: the `apply_armor` read, docs/re/content.md section 9.

### Why a timer can't refuse in time **[log] [dis]**
- `GameMessageLoginType` 1 = SystemReady, 2 = GameplayReady reach `0x7af4e0` (client's hosted copy `0xe53730`), called once from
  `ServerReceive` at `0x7bdd52` as `(GameServer, peer, &message)`; only the message's first byte is read. Type 2 sets the
  machine's flag bit 1 and moves its records from state 2 to 3. Replication starts right after: game log `Machine '1':
  Player '0(0)' logged in`, `Replication Checkpoint 1 Set for Player 0` 36 ms later.
- A Kiln client's HELLO comes after that. Six joins: client `Send Gameplay Ready`, then
  `[ecsc] ### set tick 0 -> 12,769` 52 ms later, then the client world's first step, then `handshake: hello #1` 0-28 ms after
  it (19 joins). The HELLO is sent from `Client.Tick`, so it needs the server's first tick. Consequences: Kiln's `in game` state can't
  be used to judge a peer, and a hold must not depend on the HELLO. Hence the proof frame.

### The gate **[dis]**
- Proof: any frame on channel 12 (no vanilla code writes it). The client sends it in a mid-hook on `0x86d9f0`, the function
  that sends Gameplay Ready (`net/ClientGameplayReady`), so it's committed first in the same call; and from `ClientReceive`
  1 s and 3 s after the connection comes up.
- The server drains channel 12 right after `SyncSockets`, before the game's channel loop, so a proof that arrives with or
  before Gameplay Ready is seen first. They are two reliable channels of one connection, not one ordered stream: after a
  lost packet the proof can land behind it, and the hold covers that.
- `net/MachineLogin` is an inline hook. A held Gameplay Ready isn't passed on; it's re-issued from the after-sync hook, inside
  `ServerReceive`, the point where it would have been processed. While held, record state stays 2: no entity, no replication.
  The local machine (`peer & 0x7f == 0`, hosted or the dedicated server's own) is never held.
- The record's state-2 case (`0x7c0108`) only preloads around the spawn point; no timeout found there.
- Channel 12 on a vanilla client: the machine loop's jump table (`0x876328`) sends 12 to the default case `0x875641`, which frees
  the message. So the REJECT sent before a refusal does nothing there.

### Withholding **[dis]**
- Corrected 2026-11 (dev.28 RE [static] [lab]): objects are indexed by **machine index `peer & 0x7f`**, not
  player slot: `obj=*(world+0x15fd2a8)+machine*0x125850`. Object `+4` is player slot; **client context `obj+8`**
  starts with that slot, and prediction context is `obj+0x92c18`. `0x67d3e1` compares the context's slot with
  `entity-1` to give the player's own entity priority 0x20d. See current layouts below.
- Entities go out through a heap at `+0x8f0` (entries 0x1c: entity, last tick, entered tick, u16 priority, position), read per tick
  by `0x62b3c0`, which queues candidates for the writer `0x62c2e0`.
- `0x6691a0(storage, player, state, entity, options)` is the only push (the other references to `+0x8f0`..`+0x910` are init,
  clear and reads). `net/ReplicationEnqueue` hooks it. Skipping it leaves the entity's state with no bit 8 ("in the heap") and
  sends nothing.
- Why here and not in the writer: a heap entry older than the player's Replication Checkpoint gets +1000 priority (`0x67d539`) and
  the checkpoint is reached only when the top entry is newer (`0x6c7239`). An entity left in the heap and refused by the writer
  would hold the checkpoint until its 900-tick timeout (`0x6c71c6`).
- `0x6690b0` re-queues an entity with bit 8 clear when it changes, so a withheld moving entity is checked again per change, and
  appears on its next change if the peer proves itself later. A static one may not appear until it's relevant anew.
- Kiln-only test: `TemplateInfo` GUID, then `kiln.assets` `resource_is_new` for type `0x39768775`. Children: `EntityRecord+0x14` is
  walked up to 8 parents. Every way Kiln adds a template ends in `resource_put`: `gamedata_clones.cpp` (template clones from data packs
  and code), `native_pack.cpp` (NPC clones, quest markers and sites), `assets.json` manifests and `Assets` calls.

- Sending later **[dis] [lab]**: the hook remembers what it kept back, per slot. Once the slot is cleared, the next call of the hook for that player sends those ids from inside
  the player's own job: the game's thread and moment for that queue. An id with no state left in the player's map (`player+0x858`) has gone out of relevance and needs nothing; the game queues it again if it returns.
- Templates added after a clear **[lab]**: a clear lists kiln.assets' Kiln-only templates (`resource_list`, filtered by `resource_is_new`) and keeps that set and
  `resource_new_count` for the slot. While the count is unchanged, a cleared slot costs the hook a few loads. Once it grows, the hook walks the entity's
  templates as for a withheld slot and keeps back those outside the set, until the next clear. The count is read at most once per step: the step number moves
  in every server Pre and in the receive hook. Kiln adds templates on the tick thread, when no world job runs, so the first enqueue after one reads the new
  count. Lab, CreatureTweaks hot-loaded with three fake clients bound to free slots: the elite was spawned 57 ms after its template was registered, in the
  first step it could be. It stayed out of the slots' heaps, and went in with the next entity after the ack of the state that defines it. A game entity and an entity of an
  older Kiln template went in meanwhile.

### The guard on a Kiln client **[dis] [lab]**
- `net/CreateTemplateCall`, a mid hook on the reader's `call 0x987910` (`0x961d07`): `r14` is the `TemplateInfo`, 0 on a miss, the GUID is in `xmm6`, the entity and parent at
  `rbp+0x3cb0`, `rbp+0x3cc0` (captured in `@net.create_fields`).
- Dropping resumes at `0x961d18`, the branch the game takes when that call returns nothing: it frees what the argument set up, returns an empty result, and `0x9c70ee` discards the
  message. Hooking the miss branch itself (`0x961cc9`) would have cost nothing on a hit, but `0x961ccc` is a jump target inside the 5 bytes the hook overwrites.
- Cost: the hook's stub plus one test per create, and a kiln.assets `resource_is_new` lookup for a found template (the first entity of each Kiln-only template is logged: `net: this game creates entity N of the Kiln template <guid> (TemplateInfo ...)`); only after something was dropped on this connection, the guard's lock and a set lookup per create (a create that goes on clears its id from the dropped ones, since 0.2.0-dev.32.14).
- `0x987910`'s other callers: `0x990645` is the hosted server's writer, with a template it read from a live entity. `0x96256d` is an update that carries a GUID, which is only reached once the
  reader has found the entity (`0x96235e` returns early otherwise), so its template is known. Not guarded.

- Client 27054636 (`9dc2f50d`, 0.2.0-dev.32.6; server 27054986 has the same reader) **[dis]**: the reader now tests the
  template it found (C2 `0x968438..0x968443`) and drops a miss on its own branch (C2 `0x968400`: the line
  `[ecs%c] Could not find entity template '%k' while processing a replication message. Are the game files corrupted?`
  and an empty result), so a missing template no longer reaches `net/CreateTemplateCall` (C2 `0x96848a`, r14 always a
  `TemplateInfo` there) and no longer crashes the client. The GUID moved from `xmm6` to the frame (`[rbp+0x10]`), the
  entity and parent to `rbp+0x3cc0`, `rbp+0x3cd0`. `markers.anchors.client` reads only the frame there and resolves on
  both clients.
- The guard on those readers (0.2.0-dev.32.14; clients 27054636, 27063612, 27093864, servers 27054986, 27094742 for
  `lab_selftest`) **[dis]**: `net/CreateTemplateMiss` is the game's miss branch (C2 `0x968400`, reader + `0x130`; every
  branch of the lookup that misses lands there: reader + `0xac`, `0xdd`, `0x15b`, `0x16b`, `0x173` and the loop's exit),
  and a second mid hook there only reads: the entity from the frame and the GUID from `rbp + net/create.guid` (a capture
  of the store `movdqa [rbp+0x10], xmm0`; the game's own line names the same `[rbp+0x10]`). It names the template once
  per connection (`net: this game has no template ...`, as on 26430625) and records the id, so that the call
  (`net/CreateTemplateCall`, reader + `0x1ba`) drops that create's children, resuming on the same failure branch (call +
  `0x11`, unchanged; `xmm6` is saved before the call there, so that branch restores what it expects). Both hooks or
  none. On 26430625's reader `net/CreateTemplateMiss` resolves at the call itself (the `xor r12d, r12d; mov r14, r12`
  merge falls into it) and the guard works as before. `@net.create_guard_shape` now pins only what holds on both
  readers (the call's result test, the failure branch's start); the per-shape facts moved to `net/CreateTemplateMiss`'s
  two strategies. No branch lands inside 14 bytes of either hook site
  (`tools/sigport/tests/test_net_client_guard.py`, all 7 builds). Not run in a game or a lab yet: a nettest guard lab on
  server 27054986 or 27094742 would run it on the game's reader.

| What follows a dropped create | What happens |
|---|---|
| Later updates | the update reader `0x962260` looks the entity up first and returns empty on a miss (`0x96235e`). Discarded before `processMessage`, so its `Entity %,u not found` line doesn't fill the log |
| Children | dropped too, by parent id, grandchildren included. A child that arrives before its parent is dropped stays, without a parent; the game's priority heap doesn't promise parents first, so it already has to allow that. An id is a dropped parent only until a create of it goes on (since 0.2.0-dev.32.14; should the server give a destroyed entity's id to a new one, that one's children are not dropped). Not run |
| A destroy | `0x9a2a10` looks the id up first and returns on a miss |
| Acks | Corrected dev.28 [static] [lab]: acks name **message sequence numbers**, separate from the header tick. The server records per-peer state/baselines; a dropped create does not request the missing template. Hold late templates on the server rather than relying on this guard to retry |
| Ids in components | as for a withheld entity: the client already handles ids it doesn't have. Not audited one by one |

### What can still point at a withheld entity **[dis]**, not run
| Reference | What happens |
|---|---|
| A child entity | withheld with its parent, so the client never gets a missing parent |
| An update message for it | none: updates come from the same heap |
| A destroy for it | it can be sent: type-4 messages list ids from a per-player set (`0x61e9d0`), and whether a never-created entity gets in depends on flag bits this wasn't traced to the end. The reader calls `destroyEntity` for each id (`0x677d72`), which looks the id up first and returns on a miss (`0x63e8e5`..`0x63e90b`). So harmless either way |
| Ids inside components (a follow or guard target, an owner, the NPC directory) | the client already handles ids it doesn't have: entities outside a player's relevance are never sent. No component was audited one by one |
| Knowledge ids | docs/re/quests.md section 4: the client stores ids it doesn't know and uses none. Not run |

### Entity holds **[dis]** **[data]**, not run (since 0.2.0-dev.32.16)
kiln.net.holds (`NetEntityHolds`, docs/kiln/network.md "Entity holds") is the per-entity, per-slot form of withholding,
in the same `net/ReplicationEnqueue` hook (`keep()` in net.cpp, the table in `holds.h`):
- The tick thread turns the holds (entity -> the player entities that see it) into rows (entity -> the slots it is held
  from): every slot but the local machine's (a host's own game) and those whose player a hold names. A slot whose player
  is not known yet (one who joins later) is held from. The rows are published to a sorted table that the hook reads
  lock-free (a seqlock over atomics; a read that keeps overlapping a publish keeps the entity back, to be safe).
- The hook, for any slot some row holds something from: the entity or a parent (`EntityRecord+0x14`, up to 8, the walk the
  Kiln-only test uses) held from that slot -> the push is skipped and the id remembered in the slot's kept set (as for
  withheld templates: no heap entry, so nothing holds the player's Replication Checkpoint).
- When a slot loses a hold (`release`, a new hold naming its player), it gets the resend bit: the next push for that
  player sends the kept ids from the player's own job, each looked at again (`keep()`), so one still held stays back. An
  id with no state left in the player's map has gone out of relevance and needs nothing.
- An entity the player's game already has when the hold begins: its updates are pushes like any other and stay back, so
  the copy stops changing. Its removal is no push: when it leaves the player's relevance the game's destroy list
  (type-4 messages, a per-player set, above) can still name it [inferred: that path was not traced to the end]; a player
  who joins again starts without it. Kiln sends no removal of its own.
- What the game replicates for a Flame Altar [data] (kfc decode over client 27093864's templates): `Home_Base_FlameAltar`
  (`5bcf6d3e`) carries `BaseIdComponent`/`ClientBaseIdComponent`, `Level`/`NetworkLevel`, `PlayerSpawnPoint`,
  `TriggerShape`, `Upgrade`/`ClientUpgrade` and one sub-entity, `Home_Base_Build_Inhibitor` (`82c3e0ed`: `NoBuildZone`,
  `ClientNoBuildZone`, `TriggerShape`), held with it by the parent walk. It has no `MapMarker`: the marker is on the
  level models `Home_Base_FlameAltar_Level0_Unclaimed`, `_Level1`..`_Level5` (`DoNotSave`), the `upgradeEntity` of each
  level in both `Upgrade` (server) and `ClientUpgrade` (the client spawns its own) [inferred: a game that never gets the
  altar has no `ClientUpgrade` to spawn a marker from]. The base zones go to every peer as the three zone lists
  (`0x61a780`, build.md section 12: bounds and counts, no altar entity), so a game that never gets the altar still has the
  zone's bounds; its own no-build zone around the altar (`ClientNoBuildZone`) is missing there, the server's stands.
  **What a game without Kiln shows for a base whose altar it never got (map, base list, building inside the zone) is
  not seen yet.**
- Cost: while a row holds something from a slot, every push for that slot walks the entity's parents in the table (at
  most 9 binary searches and 8 record reads). Not measured.

### Lab results (no client)
Simulated peers on the lab transport run the real managed decisions, native gate state and timers, and the real entity and template reads. The queue hook and the create guard also ran on the game's own functions, through `lab_selftest` (below). Nothing in a lab sends a real Gameplay Ready, so that hook has only been installed and resolved.
| Config | Result | What it shows |
|---|---|---|
| net-test only | nettest 93/0 | world 12269 templates, kiln.assets 0; gate off; `passed the gate` in 0.10 s under `modSync: off` and `warn`; never judged later |
| 9 mods adding content, net-test | nettest 120/0 (`--game-templates 12269`) | 12279 in the world - 12269 = 10 = `resource_new_count`, listed below; refuse at 5.6 s; let in at 5.7 s under `modSync: off`; a real entity of each is withheld, a Vukah isn't; a Kiln client without `npcsample` and `quests-sample` refused by default with both named and the modpack in the REJECT, let in by a set `warn` or `off` |
| the gate, queue and guard patterns broken in the lab's sigdb | nettest 28/0 (`handshake,echo,vanilla`) | `gate NOT available`, `withholding NOT available`, `no guard on the game's create path`; `vanilla clients are refused: the server has 10 template(s) only Kiln has`; refused under `modSync: off` too; Kiln peers join as before |
| sync-test, bigstacks, assets-test | synctest 35/0, assets-test 8/0 | nothing else moved |
| unit tests, `managed/tests/Kiln.Network.Tests` | 37/0 | policy, gate mode, deadlines, what counts as stating `modSync` |

Guard and resend on the game's own code (the server exe has the same reader and relevance step, so `lab_selftest` calls those on a free player slot, no client):
- reader with a missing GUID: dropped through the real failure branch, empty result, no fault; the same GUID again: dropped, no second log line; a known template whose parent or grandparent was dropped: dropped;
- reader with a known template and no parent: the guard leaves it alone and the reader goes on through the moved call, as far as its message store (rva `0x6747df`), an assert a server world hits because it has no such store; the test catches it. So the found path past the hook has run only up to there, not to a created entity: that's client check 3;
- relevance step: a game entity enters the heap (1), a Kiln entity stays out on a withheld slot (still 1), and after clearing, the next entity brings the kept one along (3).
- Not exercised: the byte that names a joined player's slot. A free slot's is 0xFF; a real player's is read in code only (`0x67d3e1`). Client check 6 shows it through the `withheld=` counter.

The 10: `Kiln_Elite_Vukah` (CreatureTweaks, data pack), `Kiln_Test_Elite_Vukah` (gamedata-test), `Kiln_NpcSample_Tobin`, `Kiln_QuestsSample_Warden` (NPC clones), six `Kiln_Marker_*`. FireNova, NewItems, SpellTweaks and EliteVukah add no template: EliteVukah's elites use the game's. Each elite has 3 children, withheld through the parent walk. Children of other Kiln entities have game templates (`Hookshot_Pull_Entity_To_Player`, `VFX_SubEntity_Toggle_Signal_Link_...`), so the walk is needed. Tobin's spawned copy was removed by the game before it could be read (`removed by the game`); his template is on the list.

### Client checks (launches are on hold: all unproven)
Lab with no `labPort`, real client through `play-once` mode vanilla unless noted, LOCAL characters only.
1. **Vanilla, new character, lab with quests-sample and npcsample** (refuse): loading screen for about 7 s, then the game's dialog, back to the
   menu, no crash, nothing in `crash_dumps`. Lab: `net: peer 0x.. sent Gameplay Ready with no proof of Kiln: held`, `has no Kiln (vanilla
   client): refusing`, `kick ... rc 0`, no `Replication Checkpoint` in the game log, no `Machine '..' logged in`.
2. **Same, a character with the Epic Glacier equipped**: same outcome. The `apply_armor` path needs world data, which never comes.
3. **Kiln client, same lab**: `net: peer 0x.. has Kiln` before `in game`, no `held` line, join and handshake as before, join time unchanged.
4. **Vanilla, `kickReason: 5`**: which text the dialog shows, against reason 1's "An update of the game is available". Keep the less misleading one.
5. **Vanilla, lab with no mods** (baseline): joins and plays, no `held` line, join time as on a server without Kiln.
6. **Vanilla, new character, lab with `modSync: off`, quests-sample and npcsample**: after the hold it joins and plays, no crash; no Tobin, Warden or quest marker in sight;
   `letting it in`; with net-test on the lab, its `gate` control's `withheld=` counter rises. Watch: the loading screen ends (Replication Checkpoint reached, no `Timed Out`); the journal; talking to vanilla NPCs.
7. **Vanilla, a character with the Glacier, same lab**: expected to crash in `apply_armor` (the known limit). Confirm it, and which item state avoids it.
8. **Vanilla and Kiln client together on that lab**: the Kiln client sees Tobin, the vanilla one doesn't, neither crashes. Hot-spawn `Kiln_Elite_Vukah` near the vanilla client: not sent, no crash.
9. **Hosted Kiln world, vanilla guest** if a second account is available: same as 1. The host's own client is never held.
10. **Old Kiln build** if one is kept: refused with Kiln's text, as network.md says.
11. **Kiln client without npcsample and quests-sample, `network.json` with `"modSync": "warn"`, lab with both**: no crash. kiln.log has one `this game has no template` line per template however long you stay, no Tobin or Warden in sight, and the Kiln menu's Network tab lists both mods. Walk past where they stand. Then leave and rejoin: same.
12. **Kiln client without CreatureTweaks, a `Kiln_Elite_Vukah` already alive near the spawn point** (`clients: "kiln"`): no crash, no `this game has no template` line, the elite is there and fights. Lab order: `has the server's definitions after N ms`, then the entity. Join a few times.
13. **Kiln client, all mods**: Tobin, the Warden and markers appear within about a second of the world; note `has the server's definitions after N ms` and whether anything visibly pops in. Quests still work (Q3, N2).
14. **Kiln client, spawn the elite right after a hot reload that adds it**: no crash, the elite appears after `content state ... applied`.
    Lab: `net: peer 0x.. (slot N): entity E of the Kiln template 6b1e0c52-..., added after its last content ack, waits for its next one`,
    then `<player>: content state 623e3255 applied`, then `net: peer 0x.. cleared again: ... 1 kept-back entity goes out`. Client: the
    `template Kiln_Elite_Vukah ... registered in the client world` line comes before any line about that entity, and there's no
    `this game has no template 6b1e0c52` line.
15. **The game's log after 11**: no flood of `processMessage UpdateEntity`, frame rate unchanged near the missing NPC.
16. **Same client, `modSync` not set (the default)**, also with net-test on the lab (no `clients`): Kiln's toast names the server and both mods (not net-test) before the game's dialog and stays over it, then shows again at the main menu; back to the menu, no crash. kiln.log: `ui: refusal shown: ...` and `ui: refusal shown again at the main menu`, `last-server.json: rejected ... missing npcsample, quests-sample`. Lab: `refusing ... quests-sample ...`, `kick`. `kiln/state/last-server.json`: `"outcome": "rejected"`, `missing` the two mods, `required` all three. The launcher's Play page shows the Refused banner without a modpack (Dismiss hides it); with a modpack published on the lab, the banner offers it.

## Ending a machine (dev.28; server 26430253, `f0d824be…`) **[static] [lab]**
The game's own kick of a machine, below the login result (`SendLoginResult` is a message the client acts on; this one
does not need the client). kiln.net uses it only when the login failure cannot reach a refused peer (`net.disconnect`,
`sigdb/symbols/server.d/net.json`). Full notes: the wave's `out/15a-net-admission/kick-fallback/NOTES.md`.
- `SessionKickMachine(session, machine, ban)` `0xa02c90`: builds session command 3 (`+0x604` machine handle, `+0x608`
  ban) on its stack, pushes it into the session's command queue (`session+0x78c8`, spin-locked ring of 0x640-byte
  entries, `0xa08590`; it waits only while the ring is full) and counts it (`session+0x78c0`). The session object here is
  `GameServer+0x10`, the same object as the socket set's first word (GameServer init `0x7ab000` stores the setup's
  session in both). The session's own state lives at `session+0x4dd0` (SessionRead adds it too).
- The game calls it on the GameServer thread, from the account actions `0x7a6e50` (inside `GameServer::update`
  `0x7bbeb0`, which also calls `ServerReceive`): kick = ban 0 unless the player record's flag bit 0 (`+0x10`) is set,
  ban = ban 1 (and the account goes on the ban list first). The handle is the player record's peer (`gs.records +
  rec.peer`), the same handle as the machine slots.
- The session thread (`0xa09c20`, about every 5 ms) pops the command at the start of its update (`0xa13130`) and runs
  `kickMachine` `0xa00040`: the host machine (`[session] Host machine can't be kicked from the session.`) and a handle
  that names no machine (`[session] Tried to kick out not registered machine with handle %i.`) are refused with an
  error line; otherwise it sends the machine the session's kick message, ignores that machine's session messages from
  now on, and arms a 1 s timer (`session+0x4dd0+0x11418`, 17 entries).
- When the timer runs out (session update `0xa12de0`, while the session is in game) it calls the online layer's
  `removePeer` `0x9cfeb0` through the provider (`0x9d0050` → vtable `0x132fee8` slot `0x108` → `0x9d0010`): Steam
  `CloseConnection(connection, 1000, …, linger)` and the peer is gone. `removePeer` is also what the online layer calls
  for a peer that timed out (`0x9ee8e0`, "[online] Timeout for peer %k") and for a peer's own disconnect message.
- **[lab]** (no client; `nettest --only admission_fallback`): kiln.net's `lab_selftest` called it on the lab server for
  the server's own machine index. The session thread answered in the game's log: handle 0 → `[E …] [session] Tried to kick
  out not registered machine with handle 0.`, handle 0x80 → `[E …] [session] Host machine can't be kicked from the
  session.` So the server's own machine is 0x80 (index 0, generation 1; the log's "Add local machine index 0 (id: 0)"
  gives the index), the session pointer and the command reach `kickMachine`, and the server goes on. A remote machine was
  never kicked: the lab has no game connection.
- Not traced: the session's teardown after `removePeer` down to the GameServer's machine slot (expected as for a timed-out
  peer). The client exe has the same functions (`net/SessionKickMachine` at `0xa6edc0` on 26430625, through
  `@net.account_kick`), but its command layout differs and was not checked (`@net.session_kick_command` matches no client
  build). kiln.net uses the session kick in the server exe only (a hosted world keeps a refused peer blocked), so since
  0.2.0-dev.32.14 the client declares none of these names (`sigdb/symbols/client.d/net.json`) and
  does not report `net.disconnect` as off.

## Not verified / open
1. The per-message maximum at runtime (expected 8192 or 16384 bytes): real-client frames were small (≤ 336 bytes);
   fragments were tested over the lab transport only. Kiln's protocol tolerates reordering (fragments carry indices)
   but expects reliability.
2. The "communication allowed mask" / "block mask" (`[session] Setting block mask of client %d to %08x:%08x`) look
   like per-player communication privacy (32 players, voice/text). Assumed not to gate game channels.
3. Vanilla peers (a Kiln client on a vanilla server, a vanilla client on a Kiln server), `requireKiln`, and the
   vanilla timeout; reason 5 ("Generic") as a less misleading `kickReason`.


## Replication pipeline (dev.28; server 26430253 / client 26430625)

S `f0d824be…`, C `5d9ef2f1…`; C send-side addresses are the hosted server copies. Source: dev.28 dossier chapters
11/15, replication REPORT/VERIFY: 24 confirmed, six confirmed with corrections, no refuted claims. Corrections to
maxMsg width, Merge, StateIndex, state trailers and GUID hashing are included here. `[seen]` is coordinator-run
sessions 2 (hosted) and 4 (joined); no new game run is implied.

### Frame, jobs and ownership [static] [lab] [seen]

Server frame: ServerReceive → simulation → **WaitWorldJobs** → apply queued acks/reset empty machines →
RelevanceDriver (wait) → SendStep/Prepare (wait for per-player/channel writer jobs) → RunBatches (wait for send
callbacks). QueueReader, EntityWriter, Snapshot, DeltaWriter and SendCallback run on world job threads, after sim
jobs finish, with the tick thread waiting. Different players/channels are concurrent. Hooks may read the quiet world
and modify only their own per-(machine,channel) buffers/snapshot; no tick-only API or shared mutable pool without
synchronization. Client receive/store/decode/process/merge/apply all ran on the client's main thread; hosted server
world had its separate GameServer thread.

| Signature name / Win64 contract | Server | Client | Evidence |
|---|---|---|---|
| `repl/SendStep`: `void(GameServer*)` | `0x7bb770` | `0xe5f330` | [static] [lab] |
| `repl/Prepare`: `void(Batches*,World*,const Items*,u8 alsoPrediction)` | `0x62b390` | `0x98f500` | [lab] |
| `repl/PrepareInner`: same, Items by-value pair | `0x62bc80` | `0x98fdf0` | [static] |
| `repl/QueueReader`: `void(World*,Ctx*,u8 machine,u64 maxMsg,u8 pred)` | `0x62b3c0` | `0x98f530` | [static], width corrected |
| `repl/EntityWriter`: `bool(WriterOut*,const WriterArgs*)` | `0x62c2e0` | `0x990450` | [lab] |
| `repl/Snapshot`: `StateRef*(out,SnapArgs*)` | `0x622d50` | `0x986ec0` | [static] [lab] |
| `repl/SnapshotReturn`: post-call site, RAX=&StateRef | `0x62c530` | `0x9906a0` | [static] |
| `repl/TemplateState`: `StateRef*(out,TArgs*)` | `0x6237a0` | `0x987910` | [lab] |
| `repl/StateIndex`: `void(u8 index[0x7d0],const State*,Registry*)` | `0x64bbd0` | `0x9afd40` | [lab]; **zero output first** |
| `repl/DeltaWriter`: `bool(BitWriter*,Registry*,snap,base,u8 templateFlag,const State** baseRef,u8 pred)` | `0x6214a0` | `0x985610` | [lab] |
| `repl/GenericDelta`: `bool(u8*out,u64*outLen,u64 cap,const u8*snap,const u8*base,u64 size)` | `0x549530` | `0x889a40` | [static] [lab via decode] |
| `repl/Decode`: `StateRef*(out,Alloc*,const Slice*,base,u8 pred,Registry*,u32 tick,void* zero)` | `0x6002e0` | `0x9646d0` | [lab] |
| `repl/RunBatches`: `void(World*,Batches*,void(*cb)(CbPair*),void* user)` | `0x64dad0` | `0x9b1c40` | [static] |
| `repl/SendCallback`: `void(CbPair* {GameServer*,Batch*})` | `0x7adb70` | `0xe51e90` | [lab] |
| `repl/RecordSent`: `void(World*,const MsgEntry*,u64 machine,u8 pred)` | `0x64d620` | `0x9b1790` | [lab] |
| `repl/AckReceive`: `void(World*,u8 machine,const Slice*,u8 pred)` | `0x6620f0` | `0x9c6140` | [lab] |
| `repl/AckProcess`: `void(World*,u8 machine)` | `0x677080` | `0x9db190` | [lab] |
| `repl/AckContext`: `void(Ctx*,const U32List*)` | `0x677500` | `0x9db610` | [static] [lab] |
| `repl/EcsReset`: `void(World*,u64 machine,const Slice* ids,u8 pred)` | `0x689920` | `0x9ed780` | [lab] [seen] |
| `repl/ResetMachine`: `void(World*,u8 machine)` | `0x686af0` | `0x9eab50` | [lab] |
| `repl/RelevanceDriver` / `RelevanceStep`: `void(World*)` / `void(Ctx*,World*)` | `0x6c8c10` / `0x676e40` | `0xa2c360` / `0x9daf50` | [lab] |
| `repl/MarkReplication` | `0x66f2c0` | `0x9d33d0` | [static] [lab via tracked writes] |

Items = `{Item12* ptr,u64 count}`; Item12 = `{u8 machine,u8 slot,u16 pad,u32 max4,u32 max5}`. The maxima from
S `0xa01ba0` are **message-size limits**, not bandwidth. Zero-extend the u32 into QueueReader's u64 argument.
Batch 24 B: MsgEntry* `+0`, count `+8`, machine `+0x10`, pred `+0x11`, sent u32 `+0x14`. MsgEntry 32 B: type byte,
seq u32, data pointer, size u64, trailer pointer. Entry type 4 means entity payload; 5 destroy list; 0/2 frame/handshake.
Do not confuse these with header kinds.

World W: Storage `W+0xe179c0`, registry `R=*Storage=W+0x928`, server tick u32 `W+0xe17e9c`, replicated player-slot
mask u16 `W+0x15d3c90` (Storage `+0x7bc2d0`). Objects pointer/count `W+0x15fd2a8/+0x15fd2b0`: **17 objects,
stride 0x125850, indexed by machine**, object active `+0`, slot `+4`, client context `+8`, prediction `+0x92c18`.
This slot mask is not the scheduler live-player mask `storage+0x7ddc0a`. [static] [lab]

Context: slot `+0`, handshake-acked `+1`, handshake seq u32 `+4`, message list `+0x10`, to-write ring `+0x48`,
entity state map `+0x858`, priority heap `+0x8f0`, sent-message map `+0x70918`, state pool `+0x8da20`, unchanged
counter `+0x8db78`, next seq `+0x8db9c`, newly relevant entries `+0x8dba0` (stride 0x14, count u16 `+0x92ba0`).
PerPlayerState 0x20 B: created/acked `+0`, flags `+1` (8=in heap), enqueue tick `+4`, versions `+8/+0xc`, baseline
A/B pointers `+0x10/+0x18`. Before handshake ack only the type-2 handshake is emitted every 60 ticks. [static] [lab]

Entity Record: id `+0x10`, parent `+0x14`, archetype `+0x18`, chunk `+0x20`, TemplateInfo `+0x28`, chunk index
`+0x30`, whole-set row u16 `+0x36`, **network row** u16 `+0x38`. Network-row table Storage `+0xb0`, stride 80 B.
Registry `R+0x745810` template map uses GUID's first u32 **as hash input**, masks by cap-1 then linear probes with
full-GUID compares; it is not the final slot. Registry replication-bit mask `+0x190` had 98 components, versioned
mask `+0x1e0` 112; codec slots `+0x118` had five custom-coded components. These are lab counts, not array widths.

### Writer state and borrowed memory [static] [lab]

WriterArgs is **0x48 B**, callback-local: stream** `+0`, World* `+8`, Storage* `+0x10`, WriterEntry*
`+0x18` (`{u32 entity,u8 kind}`), Ctx* `+0x20`, zero u64 `+0x28`, maxMsg u64 `+0x30` (0=unlimited), tick u32
`+0x38`, seq u32 `+0x3c`, player slot byte `+0x40`, pred byte `+0x41`. Kind 0=create/template baseline;
1=acked A; 2=newest B/A/template. QueueReader chooses kind 1 when `(tick+entity)&3==0`, else 2 for updates.
WriterOut `{Record*,State*,u8 skipped}`: false=entity absent; true/skipped=1 means unchanged or too large (only
unchanged increments `ctx+0x8db78`); true/skipped=0 appends a message. Call original once, then inspect output.
The resulting snapshot becomes a baseline only after ack. Scratch `temp=1` snapshots are sent but not retained.

SnapArgs: `{Alloc* playerPool=ctx+0x8da20,Holder* temp,Registry*,Storage*,u32 tick,Record*,u8 pred}`;
TArgs `{Holder*,Registry*,TemplateInfo*,u8 pred}`. StateRef `{State*,u8 temp}`. For direct TemplateState/Decode,
use a caller-owned Alloc object: vtable `+8 alloc(self,u64 size,u64 align,u64 flags,u64 tag)`, `+0x10 free(self,p,0)`.
Do not take a player's pool outside its jobs. Holder `{Alloc*,blocks[4],u8 n,pad[7]}` is zeroed/one-call-only;
a fifth allocation is fatal. Free nonreturned tracked blocks and later the returned state through that Alloc.
Decode owns its new state, borrows baseline, returns null on failure; empty payload copies baseline. StateIndex
**must be zeroed before each call**: sparse decoding ORs mask bits and leaves absent entries unchanged.

### Channel sets, tracked writes and wire format [static] [lab]

Snapshot **client channel**: entity network row `Record+0x38`, filtered by `usage&7`; **prediction**: archetype mask
minus registry `+0x140`, filtered by `usage&0x38`. Template defaults use a **different** rule: client `usage&0x10 &&
usage&1`, prediction `!no_prediction`. The can sent ItemState, NetworkFuel, **UsedItem** on client channel;
prediction also sent Fuel, FuelSetup, OwnerRelationship. The 98 replication-bit components are not the whole wire set.

Where `usage` comes from (0.2.0-dev.32.17, GitHub kiln#183) [static, all seven builds]: the scheduler sets it from the
programs, after registration (client 26430625 `0x9f3c50` calls `0x9f3db0` once per program entry; server 26430253
`0x68fdf0` / `0x68ff50`; the two functions are instruction for instruction the same on every pinned client and server).
For each type a program reads (read, read_opt, with, other_read) it ORs 1 into the descriptor's `+0xb0` when the entry's
flags (`+0x20`) have bit 0x1 (a client-world program), else 8; a template read (tpl, tpl_opt, other_tpl) 4, else 0x20; a
write (write, write_opt, other_write, other_write_unser) 2, else 0x10. Then every type with 0x10 and 1 gets the
registry's replication bit (`+0x190`, `world/registry.replicated`). So `usage&7` is "some client-world program uses it",
`usage&0x38` "some other program does", and the replication bit "a server program writes it and a client program
reads it". `TeleportCount` is 0x11 on every pinned build (`render_transform_with_teleport`, flags 0x1, reads it; the
server's `teleport`, flags 0x10, writes it): the client world's copy is replicated, which is what kiln.rules' landing
read relies on (sigdb `rules/ComponentUsage`, docs/kiln/services/rules.md "Protected teleport").

WriteOther → WriteMark S `0x66f170` → MarkReplication marks an entity when slot mask!=0 and type has its replication
bit. The **client channel** re-snapshots only when the entity version moves; a sent component without that bit can
be stale. Prediction compares the **current world tick** every tick, so this staleness warning is client-channel-only.
Tracked Fuel writes yielded derived NetworkFuel updates. A byte-neutral write_other touch through a valid declared
replication-bit carrier produced **10 touches → 40 re-snapshots on four fake players**, zero without. It changes no
component bytes. Four carriers covered all 2819 entities in that lab, not necessarily every future archetype.

Entity header: `u32 (tick<<3)|kind; u32 seq; u32 entity`. Create kind 2: parent u32, GUID[16], byte 0; update kind 3:
baseline u32 (bit 31=acked A), GUID only when baseline=0. Then u16 length/payload. Tick is server tick; seq is what
acks name. Client stale rejection uses last tick for `entity&0x1ff`. [lab] 30/30 captured payloads parsed exactly.

Payload LSB-first: three present flags; removed/added/changed counts 6/6/8 bits; 10-bit component indices,
added/changed version-present bit plus optional u8 version; changed adds u16 `(size<<1)|isDelta`. Byte-align, then
raw/custom/generic-XOR-delta blobs. Generic delta encodes unchanged and changed run counts (`0xff` extensions),
XOR bytes; if not smaller than raw, sends raw.

State blob: `{u16 size,u16 dataComponentCount,u32 tick}`, list of u16 indices (optional u8 version), then **whole
component set** (not just fields carrying bytes): fewer than 40 uses `u8 0,u8 count,u16[count]`; 40..640 uses
`u8 1,80-byte mask`; then per-type-aligned data. StateIndex zeroed 0x7d0 B: u16 data offsets `+0x280` from state+8,
whole-set mask `+0x780`. The older small-list-only description was incomplete (VERIFY claim 13).

Destroy header kind 4: tick/kind, seq, `u8 nA,u8 nB`, then u32 ids. A=destroyed, B=left relevance; client reasons
0/2 respectively. Writer S `0x61e9d0` / C `0x982b40` reads context destroy set `+0x92bb0`, flags `+0x92be8`,
up to 127 ids/message and ten messages/frame. [lab] Chest take-out produced lists on both channels; [seen] joined
session counted 473 reason-0 / 5508 reason-2 destroys, relevance bursts confirming B. Ack format:
`u8 0,u32 firstSeq`, then delta byte 1..254, `0xff n` consecutive, or `0x00 u32` explicit. EcsReset makes the next
message a create. Full message/codec listings stay in chapter 11.

### Client apply paths: channel 4 is not Merge [static] [seen]

| Function / contract | S copy | C |
|---|---|---|
| ClientStore: `void(World*,const Slice*,u8 pred)` | `0x662960` | `0x9c69b0` |
| CreateReader / UpdateReader | `0x5fd6e0` / `0x5fddb0` | `0x961b90` / `0x962260` |
| StoreState: `bool(Alloc*,StateTable*,u32 entity,State*)` | `0x5fcd90` | `0x961240` |
| ProcessMessages: `void(World*)`, **both loops** | `0x678db0` | `0x9dcec0` |
| ProcessClientMessage: `void(World*,ClientRecord* {u32* msg,u64})` | `0x6776e0` | `0x9db7f0` |
| ApplyClientState: `bool(Storage*,Record*,const State*)` | `0x6c17f0` | `0xa24f40` |
| ProcessPredictionMessage: `void(PredStorage*,ClientRecord*)` | `0x6785c0` | `0x9dc6d0` |
| Merge: `void(Alloc*,Registry*,MergedState** retained,u32 tick,const State* incoming)` | `0x61a2c0` | `0x97e430` |
| ApplyMap / ApplyEntity | `0x6c4790` / `0x62f260` | `0xa27ee0` / `0x9933d0` |
| StateAt | `0x64f470` | `0x9b35e0` |
| createEntityWithId | — | `0x987e50` |
| DestroyEntity: `bool(Storage*,u32 entity,u8 mode,u8 skipReplication)`: 0/1 in AL only, upper RAX unspecified; mode 2 = unload (no removed bit, event kind 1, players' destroy-list B; compares S `0x63e95d`/`0x63ea82`/`0x63eb1a`/`0x63ec6f`), other = real destroy (removed bit, event kind 2, list A); skipReplication non-zero skips queuing the id into every player's destroy sets (S `0x63ea90` `test r15b,r15b`, C `0x9a2c00`) (corrected from u64: `mov al,1` S `0x63ede8` / C `0x9a2f58`, `xor al,al` S `0x63edec` / C `0x9a2f5c`, no later RAX write) [static] | `0x63e8a0` | `0x9a2a10` |

ClientStore decodes immediately using template/prior baseline and StoreState retains up to **32 states/entity**
(oldest freed via Alloc). Bucket map `W+0x15f5788`, stride 0x58, client records `+8`, prediction `+0x30`.
First packet initializes client tick to **received tick+10**, not ten ticks behind. VERIFY corrected that earlier
inference. [seen] Joined session measured client tick 1–6 ahead of newest received server tick (median 3), with
join/respawn spikes: client messages applied in the first reached step after arrival, not a ten-tick playout buffer.

- Channel 4: ProcessMessages → **ProcessClientMessage** → createEntityWithId/StateIndex for creates,
  StateAt/**ApplyClientState** for updates, DestroyEntity for destroy lists. Session 4: 12288 creates + 219714 updates
  = 232002 channel-4 decodes; ApplyClientState also ran for some creates. No channel-4 Merge path.
- Channel 5: ProcessPredictionMessage → **Merge** into prediction map `+0x7df588` (0x28 B entries) → ApplyMap →
  ApplyEntity. ApplyMap forwards its input **+0x140**; Merge's third arg is a retained-state **pointer-to-pointer**,
  not a state value. Session 2 Merge counts tracked channel-5 decodes. Interpolation was not decoded in this research.

Ids are u32 server ids, preserved by client creation (0.2.0-dev.29.18 static read, client 26430625: ProcessClientMessage's
create case passes the header's `u32 entity` at `msg+8` to createEntityWithId 0x987e50 at 0x9dbcb8, which keeps a
nonzero id as given; an id already in the client storage's entity map is updated instead; docs/re/world.md "A mod's
client-world program and wraps"). Bit-31 ids are **world-group**, not a client-local range:
`group=(id>>20)&0x7ff`, `index=id&0x3ffff`. Two appeared on the real prediction channel; for client-made ids see
"Client-local entity ids (Q6)" below. Prediction carried a small control/touch-related set; observations do not identify every
member or establish a distance-only policy.

**Client-local entity ids (Q6; dev.31 static pass, client 26430625) [static].** Every ECS entity id comes from
`createEntityWithId` client `0x987e50` `u32(Storage*, u32 id, const SpawnRequest*, const void* mask)`. A nonzero id is
used as given (bit-31 ids go to their world group, client `0x98884e`); id 0 takes the next value of that storage's own
counter, `lock xadd dword [storage+0x498]` then +1 (client `0x988933..0x98893f`), the only atomic increment of `+0x498`
in the exe; a nonzero id never moves it. Every storage starts the counter at `0x3ff` (Storage init client `0x95aec0`,
from the ECS world setup `0x983140` that builds the per-kind storages), so the first allocated id is 1024 and 1..1023
stay for players (slot + 1). The only other writer is the snapshot restore client `0x977e00` (from `0xa00de0`, one of
32 saved ticks), which puts the counter back with the entity map. So the server, prediction and client storages each
count 1024, 1025, ... on their own: **there is no client-local id range** (no high bit, no offset), and a purely
client-made entity would take the same range the server hands out. The 8 direct call sites of `0x987e50`:
ProcessClientMessage at `0x9dbcb8` (the header's id); player characters (slot + 1) at `0x98cfd6` (from `0x98cf90`,
reached from the "[server]" player join `0xe627e0`) and `0x99a0a7` (in `0x999600`); world-group ids at `0x9d2a5e`
(in `0x9d1e10`); a deferred create from a record that carries its own id at `0xa22bc3` (in `0xa22a70`, from the
per-storage step pass `0xa2c660`, which skips prediction storages); and three id-0 sites: the World wrappers
`0x984e50` (tail jump `0x984e63`) and `0x984e70` (`0x984ea9`), and `0x999600` at `0x99a0f9`. Four levels back, the
wrappers' callers are server-side only (the player join `0xe627e0`, the "[save2]" loaders `0xe55370`, `0xe568d0`,
`0xe58020` and their driver `0xe63fb0`); no ECS program update is within seven levels. This pass found **no path where
a joined client makes an id-0 entity of its own**. Were there one, the two orders differ: a local id first, then the
server's create of that id, takes ProcessClientMessage's update branch (the server's state lands on the local entity);
a server id first, then a local allocation of it, makes createEntityWithId log that the id exists and return 0 (map
find `0x9b4dc0` at `0x988954`, `0x98897c..0x988a40`): the local spawn is lost. Still open: whether a record queued for
`0xa22a70` on a joined client carries id 0; the indirect callers of `0x999600` and `0x49ba10..0x49bd20`; whether a
dedicated server restores its counter from the save (the server exe's twin, S `0x623ce0`, was not read). Client probe
that settles it: hook `0x987e50` on a joined client and a host, log storage kind (`storage+8`: 0 server, 1 prediction,
2 client), the requested id, the result and the caller for every call not from `0x9dbcb8`, and read the client
storage's counter (`World+0xe179c0+0x498`) at the join and once a minute: `0x3ff` for a whole session with building,
combat and riding means a joined client never allocates an ECS id of its own. The scans saw direct calls only (no
stored pointer to `0x987e50` exists in the file).

[seen] The host's own client **does use the session replication pipeline**, as machine 0: hosted SendCallback and
ClientStore totals matched across shutdown boundaries (136137 sent / 136133 received channel-4 messages). It does
not bypass replication by directly reading server-world components. Dedicated machine 0 has no player and receives
none. Snapshot filters/baselines therefore also matter to the host; channel-12 routing is a separate transport choice.

### Schema and receive sites (chapter 15) [static] [lab] [seen]

`repl/SchemaEncode` S `0x9a8180` / C `0x11f6420`: `void(BitCursor*,const void* msg,const Schema*)`;
SchemaDecode S `0x9a77e0` / C `0x11f5be0`: `bool(void* out,BitCursor*,const Schema*)`.
BitCursor 0x30 B: parent u64 `+0=0`, data pointer `+8`, capacityBits `+0x10`, positionBits `+0x18`, zero u64 `+0x20`,
error byte `+0x28`; size rounds `(positionBits+31)/32*4`. Schema fields are **0x40 B**, not 0x20: name `+0`, type
u32 `+8`, element parameter `+0xc`, shape `+0x10`, data offset `+0x18`, present flag/array count offset `+0x20`,
fixed count u64 `+0x28`, nested schema `+0x38`. BanListUpdate has bans/changeCounter/totalBanCount; its fixed struct
is 0x4c10 B with inline arrays, no decode heap. Field types 9..0xb remain unconfirmed; no fabricated full schema codec.

Dispatch/free sites (machine, player respectively):
- S dispatch `0x7bdc54/0x7be252`, free `0x7be0e4/0x7be74d`;
- hosted C dispatch `0xe61757/0xe61cd6`, free `0xe61827/0xe621a5`;
- client C ClientReceive `0x874ed0`, dispatch `0x874f7e/0x875704`, free `0x875641/0x875acd`.
At dispatch RAX=channel. Server read result `rbp-0x80` (data `rbp-0x68`, size `rbp-0x60`), client `rbp-0x30`
(data `rbp-0x18`, size `rbp-0x10`). Server machine peer handle `[rdi]`, player handle EDI. Free-site jump is the
natural drop path, but **drop/rewrite was not exercised**; only observation hooks were run. [static] [lab] [seen]

Current loop channel membership agrees with the earlier tables; 17 is read elsewhere, 14 has no socket. Session 4
saw all 53510 ch4/5 ack messages on server dispatch and **no ch12** dispatch on either side: Kiln drained it first.
Item-id coverage is **67 sites in 26 components [refl] [lab registry]**, not the earlier 16-site subset; include
UsedItem and prediction-channel components (full census in chapter 15, not copied here). Vanilla tolerance of
remapped ids remains untested.

Scratch signatures: SnapshotReturn is an **ordinary address symbol** with scoped pattern/offset, not
`@repl.snapshot_call` (capture-only probes cannot yield hook addresses). Updated checks: server 67/67, client 72/72;
old server `d7baa768…` 65/67 (ProcessMessages/ApplyEntity moved). Full proposals, loopback evidence (10004 NetworkFuel
byte comparisons, 0 mismatches; identical creates with/without observe hooks), hook contracts and sidecar designs
stay in chapters 11/15. No new sidecar/filter/API implementation is implied by these notes.
