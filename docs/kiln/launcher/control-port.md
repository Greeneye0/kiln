# The Kiln control port

Status: **released** in 0.2.0-dev.33.3. Switch it on with `KILN_CONTROL=on` in the Docker image's `.env`, or
`kilnctl control enable <name>` for a kilnctl server. This page is the design it was built from, so parts of it speak of
work that was still ahead then. The launcher's side is in
[servers.md](servers.md#remote-kiln-servers-control-port), the code in `crates/kiln-manage/src/control/` (section 15).

A server host asked for this (Nexus, Kiln 301). They run several Enshrouded servers for other people on Kiln's Docker
image, and they would not give anyone SSH plus Docker access to manage them. That access is close to root on a shared
host, it can fight their orchestration (Compose, Portainer, Kubernetes), and it does not cover Podman. They proposed a
password-protected port in the image instead. On 12-13 the owner pulled "link a remote Kiln server over SSH + Docker"
from 33.1 and chose this port.

## For the owner (five minutes)

**What it is.** A server gets one TCP port, protected by TLS and a password. The Kiln Launcher, and scripts, run the
server through it:
- status, start, stop and restart;
- logs;
- mods, server settings and backups;
- updates of Kiln and the game;
- every in-game admin page.

Nobody needs Docker, SSH or the host's shell.

**Who answers.** A small program, `kilnctl control`, runs beside the game all the time. In the Docker image, the
image's manager starts it. It owns the port.
- While the game runs, it passes the admin pages' requests to Kiln.Admin inside the game, over the container's own
  loopback. Kilnwarden reaches Kiln.Admin the same way today.
- While the game is down, it answers everything that does not need the game: start, logs, mods, backups and updates.

So there is one address, one certificate and one password, and the port keeps answering through restarts and
updates. Kiln inside the game never listens on the network itself.

**Defaults**
- **Off.** A Docker host turns it on with `KILN_CONTROL=on`. The shipped compose file publishes the port on
  127.0.0.1 only, as it does Kilnwarden's, until the host sets `KILN_CONTROL_PUBLISH=0.0.0.0`.
- **Port.** TCP with the server's query port number (default 15637). The game uses UDP 15637, so one firewall rule
  by number covers both. `KILN_CONTROL_PORT` changes it.
- **Password.** Turned on without `KILN_CONTROL_PASSWORD`, the server makes a strong one: 24 characters, about 120
  bits. It shows it once in the container log, with the certificate's pin. It also writes it to
  `/data/state/control-password.txt`, which only the server's account can read.
- **TLS 1.3 always**, with a certificate the server makes for itself. The launcher remembers it on first use. If it
  changes, the launcher refuses until the user confirms.
- **The password never crosses the network**, not even inside TLS. The launcher proves that it knows it with a
  challenge-response tied to this TLS connection, so a relay in the middle cannot reuse it. The server keeps only a
  slow hash (Argon2id).
- **Three roles.**
  - `owner`: the host; everything.
  - `operator`: a customer; start, stop, restart, mods, settings, backups, updates and every in-game admin page.
  - `viewer`: status, logs and players.

  The owner makes operator and viewer logins from the launcher. **An operator who can add mods can run code on the
  server**, as the account the game runs as: a mod is code. The role limits below (no logins, tokens, password, port
  or audit log for an operator) hold in the protocol, not against a mod the operator added, which can read the
  control port's own files. Give the operator role only to someone you would let run programs on that server.
- **Wrong passwords slow down per address**: the wait doubles, up to 15 minutes. There is no account lockout, so a
  stranger cannot lock the host out. Every change goes into an audit log.
- **One process cannot stop a botnet.** A stranger with a few addresses cannot keep the owner out, but dozens of
  addresses at once can slow logins while they keep at it. Section 3, "What the port cannot do alone", says which
  firewall rule helps; the best is to open the port only to the addresses (or the VPN) that use it.
- **Files only in named areas** (mods, configs, saves, backups, logs), never a path outside them. A write that would
  leave too little disk space is refused. There is no fixed upload size limit.

**What the host does (Docker)**
1. In `.env`, set `KILN_CONTROL=on` and `KILN_CONTROL_PUBLISH=0.0.0.0`.
2. Run `docker compose up -d`.
3. Read the password and pin with `docker logs`.
4. Open TCP 15637 in the firewall, ideally only to the addresses that use it.

Nothing needs the Docker socket. Podman and Kubernetes work the same, because this is just a port of the container,
as long as the server sees each client's own address (section 3, "What the port cannot do alone").

**What the player does.** Launcher → Servers → "Link a remote Kiln server": address and password, then compare the
pin if they want. The server then has the same overview, logs, mods and admin pages as a local one.

**The `/data/mods` question.** The image copies `/data/mods` into the server at every start. So the control port edits
`/data/mods` itself:
- a mod added from the launcher is written there;
- a removed mod moves to `/data/mods/.kiln-removed/`, and a switched-off one to `/data/mods/.kiln-disabled/`. The
  copy skips both folders, so the change sticks.

The host's own drop folder keeps working. A host who wants to keep the mod list to themselves mounts `/data/mods`
read-only. The launcher then shows the mods but cannot change them, and says why. `/data/config` follows the same rule
(section 8).

**Off or not built in 33.2**
- Desktop games: no port. The launcher could offer one later, off by default.
- Windows dedicated servers: later, in `kilnctl supervise`.
- Kilnwarden stays as it is, on its own port.
- API tokens for scripts: the mechanism is built, but none exists until the host makes one.

**Your decisions:** three, in section 14, each with a recommendation. None of them blocks the first lanes.

---

## 1. Shape

```
             TLS 1.3, one TCP port (default: the query port number)
 launcher ─────────────────────────────┐
 scripts  ─────────────────────────────┤
                                       ▼
                   kilnctl control serve   (the daemon; the server's account, never root)
                   ├─ login, sessions, roles, audit, file areas
                   ├─ host ops ── Docker:  manager.sock ──► kiln_docker.manager (PID 1) ──► kilnctl run ──► game
                   │           └─ kilnctl host: systemctl --user / kilnctl start|stop|update|backup
                   └─ KAP relay ── one KAP/1 connection on 127.0.0.1 (admin-token) ──► Kiln.Admin in the game
```

**One listener: the daemon.** It owns the port whether the game runs or not. This answers the brief's first question:

- **Works while the game is down.** Start, logs, mods, backups and updates need no game.
- **TLS stays out of .NET under Wine.** Wine's SChannel does only RSA over TLS 1.2 and sends no chains. That is why
  Kilnwarden ships its own rustls DLL (`kwtls`, Kilnwarden DESIGN.md). The channel binding below needs TLS 1.3.
  - A Kiln.Admin listener would need that DLL too.
  - The daemon is Rust and already has rustls with ring (`kiln-manage`'s `web-panel` and `rented` features).
- **No change to Kiln.Admin's trust boundary.**
  - Its KAP/1 listener stays on 127.0.0.1 with the admin token.
  - The daemon reads the token as the same account, as `AdminClient::connect_dir` does.
  - The token never leaves the machine (container).
- **The connection survives restarts.** The game's half reconnects behind the daemon (section 2.3).
- **The cost.** One process of a few MB, and one loopback hop.

**Desktop games (no daemon).** Nothing listens in 33.2. Later, the launcher, which already runs beside every desktop
game, could host the same port for a game it started ("Allow remote control of this game", off by default), relaying to
that game's Kiln.Admin. There would be one implementation (`kiln_manage::control`) and one client.

**Docker: who supervises whom.** The image's Python manager stays PID 1 (after gosu): it runs the game through
`kilnctl run`, handles signals, backups, updates and the `/data` syncs. It also starts the daemon as a child and
restarts it if it dies (section 8). The daemon never starts the game itself in Docker. It asks the manager over the
existing UNIX socket `/data/state/manager.sock`, so there is only one supervisor.

## 2. Protocol: `kiln-control/1`

**One TLS 1.3 port speaking HTTP/1.1.** Inside it:
- **a WebSocket** that carries KAP/1 frames as JSON, exactly as admin-protocol.md section 12 defines them for web
  pages (the launcher and the admin pages already speak KAP);
- **a few JSON endpoints** for the login, a one-op REST shim for scripts, and file transfer.

Big files do not fit KAP's 1 MiB client frames, and HTTP moves bytes, ranges and resumes well. So files go over HTTP
and everything else is an op.

Why not raw KAP/1 over TLS:
- scripts and orchestrators would need a custom client;
- there would be no file transfer;
- the browser-side `adminWs.ts` transport could not be reused.

Why not REST only: the admin pages are built on KAP's subscriptions and pushes.

The two share one login and one op dispatcher.

### 2.1 Endpoints

| Method and path | Auth | What |
|---|---|---|
| `GET /v1/health` | none | `{ok, proto: "kiln-control/1", state}`, where `state` is `running`, `stopped`, `held`, `starting`, `stopping` or `updating`. Nothing else: no name, no version (A2S says as much). For orchestrator probes. |
| `POST /v1/login/start` | none | Login step 1 (section 3) |
| `POST /v1/login/finish` | none | Login step 2; answers a session |
| `POST /v1/logout` | session | Ends the session |
| `GET /v1/kap` (WebSocket upgrade) | session | KAP/1 frames, one per text message (section 2.3) |
| `POST /v1/op/<name>` | session or token | One op. The JSON body is its args; the answer is KAP's `res` object without `id`. |
| `PUT /v1/upload` | session or token | Body = the bytes; `Content-Length` required, `Kiln-Sha256` optional (checked when sent). Answers `{upload, bytes, sha256}`. An upload is kept 1 hour or until an op uses it. |
| `GET /v1/download/<area>/<path>` | session or token | A file from a readable area (section 6); `Range` works, for resumes |

- Errors are `{ok: false, code, error}` (plus `detail` where it helps: `disk_full` has `{need, free}`,
  `rate_limited` `{retryAfter}`) with HTTP 400, 401, 403, 404, 409, 429 (with `Retry-After`), 503 or 507; also 405
  (method), 411 (no `Content-Length` on an upload), 413 (a JSON body over 1 MiB), 416 (range), 426 (`/v1/kap` without
  an upgrade), 431 (headers over 16 KiB) and 500. The code to status table is `control::proto::http_status`.
- `POST /v1/op/<name>` answers `{ok: true, op, ms, data}`, or `{ok: false, op, ms, code, error}` with the code's status
  (`forbidden` 403, `unknown_op` 404, `refused`/`op_failed`/`conflict` 409, `game_down`/`busy`/`shutting_down` 503,
  `disk_full` 507).
- One login (or one token) has at most 64 host and Kiln.Admin ops in flight over all its connections, and the logins
  and tokens that are not owners 192 together, so the relay's one queue always has room for the owners' ops. Past
  that an op answers `busy` (503 over REST, `res{ok: false, code: "busy"}` on the socket); it did nothing and may be
  sent again.
- A session is `Authorization: Bearer kcs_<43 base64url chars>`; a token is `Bearer kct_<16 hex id>_<43 base64url
  chars>`. A token's caller is named `token:<name>` (audit, attribution); token names are unique.
- Request headers are capped at 16 KiB and JSON bodies at 1 MiB; a JSON body must arrive within 60 s (else 400 and
  `Connection: close`). An upload has no limit except the disk guard. Op names over 128 bytes are `unknown_op`.
- An upload is operator and owner only, and only the login (or the token, by its id) that sent it can hand it to an
  op. One uploader has at most 64 uploads waiting (503 `busy`). Uploads still arriving count for the disk guard. An
  upload must bring at least 16 KiB a minute, else 400 and the connection closes.
- A transfer stops when its caller does: an upload whose session has ended (logout, a password change, a removed
  login, 12 hours) or whose token was removed answers 401 `auth_required` "signed out" with `Connection: close` at
  its next minute, and a download's connection is cut within a second. A transfer's traffic counts as use of its
  session, so a long one does not end it by idling.
- **No place to sign in is 503 `full`** with `Connection: close` (`busy` keeps its other uses: 64 uploads waiting, a
  task under way, ops in flight). The request did nothing; send it again on a new connection a little later.
  - One login (or one token) holds at most 16 signed-in connections. A request that would sign in a 17th gets
    `full` "this login has 16 connections open already; close one"; its other connections keep working.
  - Logins and tokens that are not owners hold at most 48 of the 64 places together; the other 16 stay for owners.
    A non-owner request that would sign in past that gets `full` "the server is full; try again".
  - A connection that was taken by a newcomer (below) between its request and its sign-in gets the same answer.
- A connection counts as signed in while the login, token or session that signed it in lives. When that ends (a
  logout, a removed login or token, a password change, the session's end), the connection's next request finds it
  not signed in again: it is a new unsigned connection of its address (it can be taken by a newcomer, and closes
  unless it signs in anew within 60 s), or, when its address holds its 16 unsigned already, that request gets 401
  `auth_required` "signed out" with `Connection: close`.
- When all 64 connection places are taken, a new connection may take the place of the oldest connection that has
  not signed in yet, from the busiest address of the busiest site (section 3). That connection just closes; a
  client that sees its connection close before signing in opens a new one. A signed-in connection is never taken.
- A client that stops reading its answers is closed: a write that makes no progress for 60 s ends the connection
  (an answer, a download or a socket's frames), whatever the client's login.
- Connections are kept alive. A JSON request's body (at most 1 MiB) is read before any refusal, so a 401, 403 or
  429 keeps the connection (a login's `start` and `finish` must share it). A refused upload's body is not read: the
  answer says `Connection: close`, and the client opens a new connection. Clients may send
  `Expect: 100-continue` on uploads so a refusal comes before the body.
- Downloads from `logs` name the log folder first: `/v1/download/logs/<game|kiln|manager|run>/<file>`.
- `/v1/kap` without a good session or token answers HTTP 401 before the upgrade (its clients are the launcher and
  scripts, not browsers); a socket whose session ends later is closed with 4401 (a removed token: at its next frame).
  A client that stops reading its answers is closed with 1008 once 16 MiB of them wait; pushes stop at 4 MiB.
- Errors name an area and a relative path (`logs/game/x.log: not found`), never the host's folders.

### 2.2 Ops

Every op is a KAP op name.
- **Host ops** are the daemon's own and start with `host.`.
- **Every other name** is Kiln.Admin's op table, relayed while the game runs.

The same op answers the same over the WebSocket and over `POST /v1/op`.

| Op | Game | Roles | What |
|---|---|---|---|
| `host.status` | either | viewer+ | `{kind: docker\|kilnctl, state, since, held, heldBy, game: {up, build, kiln, players}, image: {tag, kiln}, control: {version, user, role}, lastExit}` |
| `host.start` | down | operator+ | Task. Clears a hold. |
| `host.stop` | up | operator+ | `seconds?`, `message?` → task. When `seconds` > 0, countdown notices go out through KAP `broadcast`. Then the manager's or kilnctl's stop (SIGINT: the game saves). The server stays **held** stopped: it is not restarted until someone starts it, also across a container restart. |
| `host.restart` | either | operator+ | `seconds?`, `message?` → task. While up, it uses Kiln.Admin's `server_restart` (countdown, save, exit 75; the manager or the systemd unit starts it again). Otherwise stop + start. |
| `host.update` | either | operator+ | `dryRun?` → task. Docker: the manager's coordinated update (backup, SteamCMD, Kiln, build packs, preflight, start), under the image's hold rule for unverified builds. kilnctl: `kilnctl update`. |
| `host.logs` | either | viewer+ (`run`: operator+, `manager`: owner; the `logs` area's rule) | `file` (`game`, `kiln`, `manager`, `run`; missing or anything else: 400), `lines?` (200; at most 5000) → `{file, lines, size}` |
| `host.mods` | either | viewer+ | `[{unit, id, name, version, kind, enabled, origin, changeable, why?, sha256, bytes}]`. `origin` is one of `folder`, `server`, `modpack`, `kilnwarden`, `kiln` (section 8). |
| `host.mods_add` | either | operator+ | `upload`, `name` (the file's name, with its extension) → task. Takes effect at the next start. |
| `host.mods_remove` | either | operator+ | `unit` |
| `host.mods_set_enabled` | either | operator+ | `unit`, `on` |
| `host.mods_removed` | either | operator+ | Lists what can be put back: `[{name, at, mods, from}]` |
| `host.mods_put_back` | either | operator+ | `name` (from `host.mods_removed`) |
| `host.settings_get` | either | viewer+ | `enshrouded_server.json` with `locked: [paths]`: keys the host's environment sets, which win at every start |
| `host.settings_set` | down (Docker `merge` and `file` mode: either) | operator+ (`queryPort`: owner) | `values` (an object of top-level keys) or `path` (`key` or `key.sub`) and `value`; refused on a locked path, and in Docker `env` mode |
| `host.config_files` | either | operator+ | `kiln/config` files, each with `origin` and `changeable` |
| `host.config_get` | either | operator+ | `file` |
| `host.config_put` | either | operator+ | `file`, `text` \| `upload` |
| `host.backups` | either | viewer+ | The image's (or kilnctl's) backups: `{name, at, reason, gameBuild, kiln, bytes, sha256}` |
| `host.backup_create` | either | operator+ | `reason?` → task |
| `host.backup_restore` | either | operator+ | `name` → task. Makes a safety backup, stops (with a countdown while up), restores, starts. |
| `host.backup_import` | either | operator+ | `upload` → validated (the image's archive layout and manifest), then listed |
| `host.backup_delete` | either | owner | `name` |
| `host.tasks`, `host.task_get` | either | viewer+ | `{id, kind, state: running\|done\|failed\|held, stage, progress, message, result, by, started, ended}` |
| `host.users` | either | owner | List logins |
| `host.user_add` | either | owner | `name`, `role`, `verifier` |
| `host.user_set_verifier` | either | owner (own login: anyone) | `name`, `verifier` |
| `host.user_remove` | either | owner | `name` |
| `host.tokens`, `host.token_add`, `host.token_remove` | either | owner | `token_add` (`name`, `role`) answers the token once; a name in use answers 409 `conflict` |
| `host.audit` | either | owner | `since?`, `limit?` |
| Kiln.Admin's ops | up | by role (section 5) | Relayed (section 2.3) |

- `verifier` is `{salt, kdf, storedKey, serverKey}`, made on the client from the new password (section 3). A
  password is never sent, not even to set it.
- Tasks: long ops answer `{task}` at once. Progress is pushed on the topic `host.tasks`.
- Other topics:
  - `host.state`: on every change, and at least every 5 s;
  - `host.log.game`, `host.log.kiln`, `host.log.manager`: new lines, followed across restarts, which KAP's own `log`
    topic cannot do.
- A Kiln.Admin op sent while the game is down answers `res{ok: false, code: "game_down"}`. That is a new KAP error
  code; clients that don't know it treat it as `op_failed` (admin-protocol.md section 4).

**As built (lane B).**
- `host.mods_add`, `host.mods_remove` and `host.mods_set_enabled` take the launcher's consent flags `byHand`,
  `skillCosts` and `changesCharacters` (booleans). A change that needs one answers 409 `refused` with
  `detail.consent` naming it, as the launcher's own dialogs do; the client asks the person and sends it again.
- `host.settings_set` uses the launcher's settings validator (`server::settings::apply_edit`). It keeps the file's
  bytes outside the changed keys, and accepts the keys the launcher's settings page edits: `name`, `slotCount`,
  `queryPort`, `enableVoiceChat`, `enableTextChat`, `voiceChatMode`, `gameSettingsPreset`, `gameSettings`,
  `userGroups`, `bannedAccounts`. `saveDirectory`, `logDirectory` and `ip` are not editable from the port.
- The game reads the file at its start and rewrites it then in its own format; it does not write it while it runs in
  anything traced (docs/re/settings.md section 5; an in-game ban may, not traced). Per host:
  - kilnctl: refused while the server runs, as the launcher's own settings page refuses it for a local server.
  - Docker `env` mode: always refused (409 `refused`, `detail.mode`); the environment writes the whole file at every
    start, so change the settings there.
  - Docker `merge` mode: written to the server's file, also while it runs (the answer's `nextStart: true` says it
    applies at the next start); refused only on the paths `settings_locks` lists.
  - Docker `file` mode: written to `/data/config/enshrouded_server.json` (which wins at every start) and, while the
    server is stopped, to the server's copy too.
- Locks and owner keys are checked against what the edit really changes (the document diffed down to single keys
  and list entries), so a client may send back the whole document it read. The answer lists the changed paths.
- A lock on one `userGroups` entry (`userGroups.N.password`, as the image's `settings_locks` gives it) covers that
  entry only: its group cannot be changed, renamed, moved or removed, and edits of the other groups go through. A
  refusal names the entry and its group (`detail.locked`, `detail.entry`, `detail.path`).
- `queryPort` is an owner's change only (403 `forbidden` for an operator): the control port listens on it unless the
  host names another port. On a kilnctl host it is locked: the instance file owns it (`kilnctl` checks that the two
  agree before a start).
- `host.settings_get` shows a viewer `"<secret>"` in place of each group's password.
- `host.backup_import` (Docker) takes `.tar.gz` and `.tar.zst` (by their magic bytes); kilnctl hosts take `.tar.gz`.
  What an archive may hold is an allowlist, read from the system's `tar` as a restore will unpack it
  (`tar -tv --numeric-owner --quoting-style=escape`, `LC_ALL=C`, without `TAR_OPTIONS`: user names are never printed,
  so one holding a line break cannot forge a line, and names are escaped and decoded):
  - plain files and folders only (no symlink, hard link, device or fifo);
  - relative names without `..`, a control character or a backslash, each named once;
  - only the save folder (`<save folder>/...`, the server's own name for it, `savegame` by default) and `kiln/data`
    (`kiln/data/...`), each a folder. Not `./` nor `kiln/`: tar would give the server folder or its `kiln` folder
    the entry's mode. A server file, a DLL, `kiln/mods` or `kiln/config` would be written into the server folder by
    a restore;
  - at most 100 000 entries and 32 MiB of listing (tar is stopped past that, so a small archive of millions of empty
    files cannot fill the daemon's memory);
  - its files' total size must fit where a restore writes them, under the disk guard (507 `disk_full`).

  Anything else answers 400 `invalid_argument` and is not kept. `kiln/data` holds Kiln.Admin's own `config.json`
  (its port, `tcp.enabled`), which an import can set as a restore can: Kiln.Admin binds loopback only, the daemon
  follows loopback endpoints only, and an operator can run code through mods anyway (section 5).
- `host.backup_restore` on a kilnctl host makes its safety backup first; when that fails, nothing is restored (and a
  server it stopped is started again). When the restore is done and the start after it fails, the answer says the
  backup was restored and where the replaced save went. The Docker restore is the manager's, with the same order:
  its safety backup fails before anything is stopped or replaced.
- `host.backup_delete` on a kilnctl host deletes only the savegame tars of `kilnctl backup`; Kiln's own backups
  (before mods are turned off, and the like) answer `refused`, as Kiln keeps and rotates them. A world that a restore
  put aside (`before-restore-<stamp>`) answers `refused` too: no rotation deletes it, only somebody at the server.
- The game log (`host.logs file: game`) is the server's `logDirectory` only when it lies inside the server folder,
  else `<server>/logs`.

### 2.3 KAP over the WebSocket

The daemon is the "host" of admin-protocol.md section 12. The socket is already signed in (the session). The page side
needs no change.

**Opening.** The daemon sends:
- `hello{proto: "kap/1", kiln, admin, server{id, name}, host{kind, game: "up"|"down"}}`;
- then `ready{session, ops, topics, limits, restart, role, user}`.

`ops` and `topics` are filtered by role. They hold the `host.*` set, plus Kiln.Admin's (from its own `ready`) while
the game is up.

**Game up or down.** When the game goes up or down, the daemon sends `bye{reason: "game_up"|"game_down"}` and closes.
The launcher's hub and the page transport already reconnect on a `bye`, re-subscribe their topics, and get the new
`ready`. Pages that check `useHasOp` hide what is gone. No new frame type is needed.

**Upstream.** The daemon has **one** KAP/1 TCP connection to Kiln.Admin, whatever the number of clients (Kiln.Admin
allows 4, and the launcher's local hub or Kilnwarden may hold others).
- It finds Kiln.Admin from `endpoint.json` and `admin-token` of the data root the server booted with
  (`admin::datadir`, the same root for status and KAP; trap 5 of the SSH lane).
- Its client name is `kiln-control/<version>`.
- It remaps request ids and keeps 64 in flight upstream, queueing up to 256 more, then answers `busy`. The queue is
  never smaller than 256 nor than lane A's op slots (`ops_others` + `ops_per_login`), so a request the daemon admitted
  is not refused again upstream. A queued request whose client goes away (a REST call cut off) gives its place back.
  A request already sent keeps its place until Kiln.Admin answers it (or the daemon's wait ends, or the connection
  does), whether its client is still there or not: Kiln.Admin counts it in flight until then, and a 65th would answer
  `busy`.
- Its wait for an answer is Kiln.Admin's own budget for the op (30 to 180 s), plus three times a `timeoutMs`
  argument (`world_ground`, `bases_place_altar`: 10 s when absent) and 15 s, so Kiln.Admin answers `timeout` first.
  A `timeoutMs` above 600 000 (10 minutes) answers `invalid_argument` and is not sent.
- It reference-counts subscriptions per topic and fans pushes out. A slow client loses pushes past 4 MiB queued, as in
  KAP. A new subscriber gets the last push again for `state` and `metrics` only; the other topics are events.
- `everyMs` of a client's `sub` is not passed upstream: one upstream subscription serves every client.
- A client that goes away while its `sub` is on the way upstream leaves nothing behind: the upstream `sub` finishes,
  and the topic is unsubscribed when nobody else holds it.
- It checks the caller's role against the op again, and never relays a `host.` name.
- Errors: these KAP codes pass through: `refused`, `op_failed`, `unknown_op`, `unknown_topic`, `busy`, `timeout`,
  `shutting_down`, `too_large`, `invalid_argument`, `not_found` and `conflict`. Any other code answers `op_failed`
  with `detail.kapCode`, so a new Kiln.Admin code cannot become a status the client does not know.

**Attribution.** The daemon fills in who asked, whatever the client sent:
- `by` = `<user> (control port)` on the ops that take it (`server_restart`, `server_restart_cancel`,
  `supervisor_set`, the update ops, `backup_delete`, `combat_tally`) and on any op the client sends a `by` with;
- `source` = `control:<user>` on `command_run`, `command_complete` and `commands_describe`, with `level` capped by role
  (owner `console`, operator `admin`, viewer `everyone`). A level above the cap is lowered to it; a level Kiln.Admin
  does not know answers `invalid_argument`.

kiln.log and the audit log then name the person.

**A stop in the middle of a request.** When the game stops (`bye{restart|shutdown}` upstream), relayed requests in
flight answer `res{ok: false, code: "shutting_down"}`.

## 3. Login: SCRAM with Argon2id, bound to the TLS channel

SCRAM's message flow (RFC 5802/7677), with Argon2id as the password hash and the TLS exporter as the channel binding
(RFC 9266 `tls-exporter`). It is spelled out here with a test vector (`schema/fixtures/control/scram.json`, as KAP's
`handshake.json`).

**Store** (per login): `salt` (16 random bytes) and `kdf = {alg: "argon2id", m: 65536, t: 3, p: 1}` (KiB,
iterations, lanes). From these:

| Value | How it is made |
|---|---|
| `SaltedPassword` | `Argon2id(password (UTF-8, NFC), salt, kdf)`, 32 bytes |
| `ClientKey` | `HMAC-SHA256(SaltedPassword, "Client Key")` |
| `StoredKey` | `SHA-256(ClientKey)` |
| `ServerKey` | `HMAC-SHA256(SaltedPassword, "Server Key")` |

Only `salt`, `kdf`, `StoredKey` and `ServerKey` are kept. They cannot be used to log in, and they are slow to guess
from.

**Exchange**
```
start   client -> {user, cnonce (32 bytes hex), cbind: "tls-exporter"}
        server -> {sid, snonce (32 bytes hex), salt, kdf, cbind: "tls-exporter"}
                                                                    (unknown user: a salt derived from a server secret,
                                                                     so it looks the same; it fails at finish)
finish  client -> {sid, proof}
        server -> {session, serverSignature, role, user, expiresAt}
```
- The server echoes `cbind`; a client refuses an answer without it ("a server that does not do the channel binding").
- `finish` goes over the TLS connection that sent `start`, and the proof uses that connection's exporter. A `finish`
  on another connection fails (`auth_failed`) and uses the `sid` up. A `sid` is used once and lives 30 s.
- `start` refuses a name no login can have (400), before anything is kept.
- The unknown user's salt is `HMAC-SHA256(secret, "salt\n" + user)`, first 16 bytes, with the secret kept in
  `auth.json`: stable across restarts, like a real one. Its keys are random, so `finish` runs the same check and fails.
  `start` makes the stand-in salt and keys for every login, known or not, so both take the same work (a test checks
  the medians stay within 1 ms; equality to the microsecond holds by construction only). A login whose verifier has a
  salt longer than 16 bytes or a KDF above the default can be told from an unknown one by its challenge; the launcher
  makes default verifiers.
- `expiresAt` is RFC 3339 UTC (the 12-hour end).

**The proof**
1. `cb = TLS-Exporter("EXPORTER-Channel-Binding", "", 32)`. Each side computes it on its own connection.
2. `AuthMessage = "kiln-control/1 scram\n" + user + "\n" + cnonce + "\n" + snonce + "\n" + hex(salt) + "\n" +
   kdf canonical JSON + "\n" + hex(cb)`.
3. `proof = ClientKey XOR HMAC(StoredKey, AuthMessage)`.

**The server's check**
1. `ClientKey' = proof XOR HMAC(StoredKey, AuthMessage)`.
2. Compare `SHA-256(ClientKey')` with `StoredKey` in constant time.
3. Answer `serverSignature = HMAC(ServerKey, AuthMessage)`.

**The client's check.** It checks `serverSignature` before it uses the session. That is mutual: the server knows the
verifier.

**What this gives**
- **A relay fails.** A relay in the middle terminates TLS itself, so its `cb` differs from the server's, and the proof
  fails.
- **The password never leaves the client.** Changing it sends a new verifier.
- **Logins cost the server almost nothing.** The client does the Argon2id; the server does HMACs only.

**The client's floor.** The launcher and kilnctl refuse:
- `kdf` below `m` 64 MiB, `t` 3 or a salt shorter than 16 bytes;
- a server that does not do the channel binding.

There is a ceiling too, so a hostile server cannot make a client allocate without bound: `m` at most 2 GiB, `t` 64,
`p` 16, a salt at most 64 bytes. The server refuses a verifier outside the same range (`host.user_add`,
`host.user_set_verifier`). `control::proto::Kdf::check` is the one rule for both.

A server in the middle could otherwise send cheap parameters and guess the password offline from one proof.

**Passwords**
- **Generated:** 24 characters from an alphabet without look-alikes (`23456789abcdefghjkmnpqrstuvwxyz`, about 119
  bits), in groups of 4 joined by `-` (`abcd-efgh-...`). The dashes are part of the password.
- **Set by the host:** at least 12 characters (the floor; section 14 lists it as a default the owner may change).
- **`KILN_CONTROL_PASSWORD`** (or `KILN_CONTROL_PASSWORD_FILE` for Docker secrets) sets the `owner` login's verifier at
  every start. The environment wins, as `KILNWARDEN_*` does. The value is never written or logged. An unchanged
  password keeps its verifier and salt (the daemon checks it against the stored one), so the launcher's stored salt
  stays right.
- **Login names:** 1 to 64 of `A-Z a-z 0-9 . _ -`, not starting with `.` or `-`. The last owner login cannot be
  removed.
- **A password change** (`host.user_set_verifier`) ends that login's other sessions; the caller's own stays. A removed
  login's sessions end at once. The owner's first change deletes `control-password.txt`.

**Sessions**
- 32 random bytes, in memory only. A daemon restart signs everyone out; the launcher signs in again from its kept
  password.
- They end after 30 minutes idle or 12 hours, and at logout.
- A user has at most 32; the oldest goes first.

**Tokens** (for scripts and panels)
- `kct_<id>_<secret>` with 32 random bytes; only the SHA-256 of the whole string is kept, compared in constant time.
- The owner makes them, with a role no higher than owner, and sees each one once.
- They can be listed (with the last use) and removed.
- They are bearers: use them only with the pin (`curl --pinnedpubkey sha256//...`).

**Limits**
- **Addresses and sites.** An "address" is an IPv4 address or an IPv6 /64 (one host usually has a whole /64);
  IPv4-mapped IPv6 counts (and is logged) as IPv4, and an IPv6 address that carries an IPv4 one (6to4 `2002::/16`,
  Teredo `2001:0::/32`) counts as that IPv4 address (one IPv4 address would otherwise be a /48 of its own). A "site"
  is an IPv4 /24 or an IPv6 /48: one home line or one tunnel gets a /56 or a /48, and the smallest IPv4 block a
  server can rent is about a /24, so a client rotating through its /64s, or through the addresses of one rented
  block, is held to its site's limits too.
- **No budget is first come, first served.** Each one that clients share is split so that no set of sites can use
  up another site's part, and each one that logins share leaves the owners theirs. The table at the end of this
  list says why each can no longer be used up against the owner.
- **Failed logins, per address:** from the 4th, the address waits 2, 4, 8 ... s, at most 15 minutes. It gets 429
  with `Retry-After`. A site waits the same way from its 13th failure, whichever of its addresses they came from. A
  success clears that login name's failures from the address and its site (not the others': a login of one's own
  does not reset the wait for guessing someone else's password). A wrong user and a wrong password look the same and
  take the same time. The failing answer that starts a wait carries `Retry-After` already. The table keeps at most
  100,000 addresses and sites (the oldest go first).
- **Login starts:** each site has its own bucket of 8, refilled at 2 a second, or slower when many sites are
  spending theirs: all buckets together refill 20 a second, split evenly between the sites whose buckets are not
  full. There is no bucket that sites share, so no site can spend another's. A site that has not used its starts
  lately gets one at once, whatever others do; one that has used its 8 gets the next within 0.5 s, or within
  (sites spending) / 20 s when more than 10 sites spend. A refused `start` gets 429 with `Retry-After` and spends
  nothing.
- **Logins pending:** 200 in all, 8 per address, 16 per site, each for 30 s at most. When 200 are pending, a new
  `start` takes the place of the oldest pending login of the busiest address in the busiest site, if that site holds
  more than the newcomer's own; otherwise, inside the newcomer's own site, of an address holding more than the
  newcomer's. When the newcomer's site has its 16, the busiest address in it gives way the same way, if it holds
  more than the newcomer's address. Only an address holding as many as the busiest of its site, or its own 8, gets
  429 (`Retry-After`: until its oldest ends); that is checked before anything is spent. A login that gave way gets
  401 `auth_failed` at its `finish`, as an expired one does.
- **Connections:** 64 in all; 16 per address before signing in (a launcher loading a page opens about 8 at once);
  16 per login or token after, and 48 for all logins and tokens that are not owners together. The PROXY header (if
  any) and the TLS handshake must finish within 10 s of the connection, and each request's headers within 10 s of
  the server waiting for them, so a connection idle that long between requests is closed too (clients open a new
  one; sessions are not tied to a connection). A connection that has not signed in within 60 s is closed, however
  busy (health probes and logins take seconds). A write that makes no progress for 60 s closes the connection, so
  a client that stops reading cannot hold its place. When all 64 are taken, a newcomer takes the place of the oldest
  connection that has not signed in yet, of the busiest address in the busiest site (if that site holds more than
  the newcomer's own; otherwise of an address in the newcomer's own site holding more than the newcomer's address).
  Signed-in connections are never taken. So addresses that keep reconnecting cannot keep the owner out unless they
  are more sites than there are places, and a rented block of addresses cannot push out anyone outside it.
  A connection whose login, token or session ends counts as unsigned again (section 2.1), so a removed token's
  connections cannot keep their places.
- **Ops in flight:** KAP's 64 per socket; 64 per login or token over all its connections; 192 for all logins and
  tokens that are not owners together (`busy` past that). The relay to Kiln.Admin is one queue (64 in flight, 256
  waiting), so the owners' ops always find room in it. There is no limit on the rate of ops.
- **Logins and tokens:** at most 256 of each (409 `refused` past that). `KILN_CONTROL_PASSWORD` always restores the
  owner, even with 256 logins.

**What one process guarantees, budget by budget.** "Others" are any clients outside the owner's site (an IPv4 /24,
an IPv6 /48), any number of them, with or without a login that is not an owner:

| Budget | Shared by | Why others cannot use it up against the owner |
|---|---|---|
| Login starts (20 a second) | sites | Each site has its own bucket; others only slow each other's refill. The owner's first start never waits for anyone else; a later one waits at most (sites spending) / 20 s. |
| Logins pending (200) | sites | A full table gives way from the busiest site; the owner's login goes only when every other site holds no more than the owner's (200 sites or more). |
| Connections not signed in (64) | sites | A full port gives way from the busiest site; the owner's connection is taken only when no other site holds more than the owner's (64 sites or more). Signed-in connections are never taken. |
| Signed-in connections (64) | logins | 16 per login or token; those that are not owners 48 together; a connection whose credential ended counts as unsigned again. |
| Ops in flight (the relay's 320) | logins | 64 per login or token; those that are not owners 192 together. |
| Failed-login waits | addresses, sites | Per address and per site only: nobody outside the owner's site can make it wait. No account lockout. |
| Argon2id | none | The server runs none (the client does, for its own login only). |
| Audit history (50 MB) | everyone | Failed logins 1 a second and each caller's refusals and sign-ins 1 a second, the rest counted; changes always written (only an operator or owner making real changes can rotate it, and each line names them). |

What it does not guarantee:
- **Many networks at once** (a botnet: hundreds of /24s or /48s in different networks, or as many cloud machines
  each with its own /48) can make the owner's site's share small: logins wait longer and, past 63 sites holding
  more than the owner, the owner's connection can be taken before it signs in. Nothing locks a login out for good,
  and the waits end when they stop. This is the firewall's job (below).
- **The owner's own site.** People in the owner's /24 (a carrier's NAT, a campus, a VPN exit) or /48 share its
  limits: a stranger there who fails logins makes the site wait (from its 13th failure), and one that spends the
  site's starts slows the owner's. Their busier addresses give way to the owner's in the pending logins and the
  connections, but the site's failure wait and start bucket are shared. Ordinary neighbours who do not use this port
  spend nothing.
- **CPU and bandwidth.** TLS handshakes cost the server more than the client; at most 64 are under way at once, so
  the owner's waits behind 63 at most, but a flood of them costs the host CPU. Rate limits per source are the
  firewall's (below).
- **Ops' cost.** A login may call what its role allows as often as it likes (64 at a time): a viewer reading logs in
  a loop costs the host work. Remove a login or token that misbehaves; its connections lose their places at their
  next request.

**Audit**
- `audit.jsonl` holds every login (ok or failed, with the address) and every op that changes something:
  `{at, user, role, ip, op, args, ok, code, ms}`. A failed login of a name this server does not have is written as
  `"user": "(unknown)"` (a password typed into the name field never lands in the log).
- Args are kept without secrets or file contents (names and sizes stay), in nested objects and arrays too. They are
  cut so that one line stays small: a string to 256 characters (ending in `…`), an array to 32 items (then a
  `"… n more"` item), an object to 32 keys (then a `"…"` key whose value is how many more), nesting to 8 levels
  (then `"…"`); args still over 4 KiB are written as `{"bytes": n}`. A code is cut to 64 characters.
- It rotates at 10 MB and keeps 5 files (`audit.jsonl`, then `audit.1.jsonl` ... `audit.4.jsonl`). `host.audit`
  reads it (`since`: RFC 3339; `limit`: 200, at most 5000; oldest first).
- Failed logins are written at most one a second (bursts of 60). The next login line written carries
  `"suppressed": n`, the failed logins left out before it. So a flood of failures cannot push the owner's history
  out of the 50 MB (that rate takes about four days to fill it).
- Per caller (a login name, or `token:<name>`), the same holds for its successful sign-ins and for its calls that
  were refused without doing anything (`forbidden`, `unknown_op`, `game_down`, `invalid_argument`, `bad_request`,
  `not_found`, `unknown_topic`, `auth_required`): at most one a second, bursts of 60. That caller's next line
  written carries `"unlisted": n`, its lines left out before it. Ops that change something, and their failures, are
  always written.
- Lines left out and not yet counted on a written line are not lost: once a minute and at shutdown the last one
  left out is written, with `suppressed` or `unlisted` counting the others (its `at` is its own time, so it can be
  older than the line before it).
- Relayed Kiln.Admin ops are audited unless they are on the viewer's read-only allowlist (section 5); refused calls
  are audited too.

**What the port cannot do alone.** One process can tell clients apart only by their address, and it cannot drop
traffic before it arrives. What it does (the table under "Limits"): no budget is first come, first served, so a few
addresses, one IPv6 line rotating its /64s, one rented IPv4 block (a /24), or dozens of networks cannot keep the
owner out; the owner's site keeps its share. What it cannot: make that share large when hundreds of networks take
turns, or stop thousands of connections a second costing the host CPU.
The host's firewall or provider does that part:
1. **Open the port only to who uses it.** The firewall rule for TCP 15637 lists the owner's and the operators'
   addresses, or the port is published on a VPN (WireGuard, Tailscale) only. This is the strongest protection, and it
   keeps the port's existence private too.
2. **Otherwise, limit new connections per source** in the firewall. For a Docker-published port, the rule goes in
   the `DOCKER-USER` chain (Docker's own rules skip `INPUT`):
   ```sh
   iptables  -I DOCKER-USER -p tcp -m conntrack --ctstate NEW --ctorigdstport 15637 \
     -m hashlimit --hashlimit-name kiln-ctl --hashlimit-mode srcip --hashlimit-above 20/minute --hashlimit-burst 20 -j DROP
   ip6tables -I DOCKER-USER -p tcp -m conntrack --ctstate NEW --ctorigdstport 15637 \
     -m hashlimit --hashlimit-name kiln-ctl6 --hashlimit-mode srcip --hashlimit-srcmask 64 --hashlimit-above 20/minute --hashlimit-burst 20 -j DROP
   ```
   Without Docker, the same match goes in `INPUT` with `--dport 15637`. The launcher opens a few connections a
   minute; 20 a minute per source leaves it room.
3. **Floods of traffic** (SYN floods, bandwidth) are the provider's: most hosts have DDoS filtering in front of their
   network. No program on the server can help with those.
4. **The server must see each client's own address.** After a login, `host.audit` (or `audit.jsonl`) shows the
   address. If every entry shows the same private address (`172.17.0.1`, `10.0.2.2`, a proxy's), the server cannot
   tell clients apart: the per-address limits become one limit for everybody, and one stranger's failed logins make
   everyone wait. That happens with:
   - a TCP proxy in front without the PROXY protocol: turn it on (section 7);
   - rootless Docker's default port forwarding, or rootless Podman with slirp4netns: use rootful Docker, Podman with
     `pasta` (the default since Podman 5), or host networking;
   - a Kubernetes Service with `externalTrafficPolicy: Cluster`: use `Local`;
   - Docker forwarding IPv6 clients to an IPv4-only container (`docker-proxy`): publish on IPv4 only, or give the
     container IPv6.
5. **People behind one NAT share an address** (a mobile carrier's, a dorm's), and people in one /24 or /48 share a
   site. A stranger on the same NAT, or in the same block, who fails logins makes them wait as well, for as long as
   the stranger keeps at it. The allowlist or a VPN (rule 1) avoids it; so does signing in from another network.

## 4. TLS and the pin

- **TLS.** rustls with ring, TLS 1.3 only, no 0-RTT (early data could be replayed).
- **The certificate.**
  - Made at first start with an ECDSA P-256 key (`rcgen`): CN `Kiln control port`, valid 10 years.
  - The key file is mode 0600.
  - `KILN_CONTROL_TLS_CERT` and `_KEY` (PEM) take a certificate of the host's own instead.
- **The pin is the SHA-256 of the key** (SubjectPublicKeyInfo), written `sha256//<base64>`: curl's `--pinnedpubkey`
  form, so scripts pin the same string. A key pin survives a certificate renewed with the same key. The log banner
  shows it next to a generated password.
- **First link.**
  1. The launcher accepts any certificate.
  2. It shows the pin and the server's name, and the user may compare the pin with the container log.
  3. It signs in.
  4. Only a successful sign-in stores the pin, with the salt and `kdf`.
- **Later.** The pin must match **before any login message is sent**. If it does not, the launcher shows "The server's
  certificate changed", with both pins: the consent flow of the rented servers' `consent_required`. Only after the user
  confirms does it sign in, and only a successful sign-in re-pins. The launcher never signs in automatically to a
  changed certificate.
- **The server name.** The launcher sends the name the user typed as SNI, which section 7 uses for proxies.

## 5. Roles

| | viewer | operator | owner |
|---|---|---|---|
| Host ops | read-only ones (table 2.2) | all except users, tokens, audit, `backup_delete`, the manager log | all |
| Kiln.Admin ops | an allowlist: `ping`, `status`, `admin_info`, `players`, `save_status`, `backup_list`, `mods`, `log_tail`, `world_status`, `gameplay_status`, `network_status`, `content_status`, `update_list`; topics `state`, `metrics`, `log`. Not `config_list` or `config_get`: a mod's config can hold a webhook URL or an API key | all except a denylist (below) | all |
| File areas | `logs` (game, kiln) | `config`, `saves` (read), `backups`, `logs` | all areas |

**The operator's denylist**
- `admin_token_rotate`;
- `login_mint` and `login_redeem` (a Kilnwarden owner login);
- `supervisor_set`;
- `command`: they use `command_run`, whose level the daemon caps at `admin`;
- `update_stage`, `update_remove`, `update_rollback` and `update_cancel`: Kiln and mod files belong to the host layer
  here (`host.mods_*`, `host.update`);
- `backup_delete`: deleting a backup is the owner's, as `host.backup_delete` is.

A Kiln.Admin op the daemon does not know (a newer Kiln) is allowed for operator and owner, and not for viewer. An
operator is the server's admin in the game anyway.

**An operator can run code on the server.** Operators add mods (`host.mods_add`), and a mod runs as the account the
game runs as, which can read the control port's state (`auth.json`, the TLS key) and Kiln.Admin's `admin-token`. So
the denylist and the host ops an operator lacks (logins, tokens, the password, the port, the audit log) are limits of
the protocol, not of what an operator can reach. This is the owner's choice: operators keep mod rights (section 14).
The launcher's role text says so where the owner picks a role.

`ready.ops` lists only what the role may call (`host.user_set_verifier` is listed for everyone: their own login's).
A `host.*` name the table does not know answers `unknown_op`. The tables are `control::proto::{HOST_OPS, HOST_TOPICS,
VIEWER_ADMIN_OPS, VIEWER_ADMIN_TOPICS, OPERATOR_DENIED_ADMIN_OPS}`; the checks `may_call_with`, `may_subscribe`,
`may_read`.

## 6. Files and the jail

Clients name an **area** and a relative path, never a host path.

| Area | Docker | kilnctl host | Read | Write |
|---|---|---|---|---|
| `mods` | `/data/mods` and the server's mod folders | the server's mod folders | through `host.mods` | through `host.mods_*` only |
| `config` | `/data/server/kiln/config` (and `/data/config`, section 8) | `kiln/config` | operator | operator, through `host.config_put` |
| `saves` | the `saveDirectory` of `enshrouded_server.json` | the same | operator (download) | through a backup restore only |
| `backups` | `/data/backups` | kilnctl's backup folder | operator | create, import and restore: operator; delete: owner |
| `logs` | `server/logs`, `server/kiln/logs`, `/data/state/logs` | the same plus kilnctl's run log | viewer (game, kiln); owner (manager) | none |

**Path rules** (`control::jail`, one function for every area):
- relative, `/`-separated;
- no `..` or `.`, no empty part, no absolute path, no `\`, NUL or `:`, nor the other characters Windows refuses
  (`< > " | ? *`, control characters), no part ending in a dot or a space;
- no Windows device names (`CON`, `NUL`, `COM1` ...) and no 8.3 short names (`MODS~1`), because the game reads these
  folders under Wine;
- opened one component at a time without following links (`openat2` with `RESOLVE_BENEATH | RESOLVE_NO_SYMLINKS`, else
  `O_NOFOLLOW` per component), so a link swapped in between a check and the open is refused too. The walk is used
  when `openat2` answers `ENOSYS` or `EPERM` (old kernels, older container seccomp profiles). No link is followed at
  all, also one that points inside the area. Files open without blocking, so a FIFO in an area is refused at once
  ("not a file") instead of hanging the daemon.
- Windows (no daemon in 33.2): path checks per component, reads only; a write is refused before anything is made.

**Writes**
- Each write goes to a temporary file in the target folder (`.kiln-tmp-<hex>`: a dot name, which the image's syncs
  skip), created exclusively and never through a link, is flushed, then renamed. A link at the target is replaced, its
  target untouched. Files belong to the server's account, because the daemon runs as it.
- **The disk guard.** A write that would leave less than 2 GiB plus the world's save folder free on that volume is
  refused (507 `disk_full`, with what is needed and what is free). This is the rule of `update_stage`.
- There is no fixed upload size limit. One uploader can have up to 64 uploads waiting for use.

## 7. Port rules

**Default.** TCP, port = the server's `queryPort`; `KILN_CONTROL_PORT` sets another. `KILN_CONTROL_BIND` is `0.0.0.0`
by default; `::` gives dual stack.

The game's UDP port and the control port's TCP port share the number without trouble. The spike, job
`1213-205551-1823216`, bound both.

**Kiln.Admin's own port.** Kiln.Admin's loopback KAP listener uses the same default: the query port number on TCP, at
127.0.0.1, in the same network namespace (a container's, or the host's). The spike shows that `0.0.0.0:P` and
`127.0.0.1:P` (TCP) refuse each other **in either order**, also with `SO_REUSEADDR` on both (EADDRINUSE). So:
1. **Kiln.Admin skips `KILN_CONTROL_PORT`** in its port-0 candidates (`TcpAdmin.Start`). It lands on query port + 1000,
   its existing fallback.
   - The manager, and `kilnctl run` for an instance with the port on, put `KILN_CONTROL_PORT` into the game's
     environment. Wine passes it through.
   - A fixed `tcp.port` in `kiln/data/kiln-admin/config.json` still wins.
2. **The daemon starts before the game** and reads Kiln.Admin's real port from `endpoint.json`.
3. **An older Kiln.Admin** can hold the port when the daemon restarts while the game runs. The daemon then tries again
   every 10 s and logs why. The next game start moves Kiln.Admin off the port.

**Docker networking.** On a bridge network (the default), each container has its own loopback, and nothing collides
between servers. With `network_mode: host`, several servers share the host's ports, so a server's Kiln.Admin fallback
(query port + 1000 ...) can meet another server's control port. Kiln.Admin then moves on, and the daemon retries.
`docker-server.md` will say to prefer bridge networking or set each server's ports.

**Publishing (compose)**
```yaml
    ports:
      - "${QUERY_PORT:-15637}:${QUERY_PORT:-15637}/udp"
      - "${KILN_CONTROL_PUBLISH:-127.0.0.1}:${KILN_CONTROL_PORT:-${QUERY_PORT:-15637}}:${KILN_CONTROL_PORT:-${QUERY_PORT:-15637}}/tcp"   # control port
```
The line follows `KILN_CONTROL_PORT` (compose's nested defaults), so a host who sets it does not edit the line. The
Dockerfile adds `EXPOSE 15637/tcp`.

**Reverse proxies**
- **A TLS-terminating proxy breaks the login.** By design, the channel binding fails. Use TCP passthrough.
- **A TCP proxy hides the clients' addresses** unless it sends the PROXY protocol (HAProxy's, v1 or v2). Turn it on
  in the proxy and name the proxy's own address in `KILN_CONTROL_PROXY_FROM` (addresses, split by commas:
  `KILN_CONTROL_PROXY_FROM=172.18.0.10`). A connection from a named address must then start with a PROXY header
  (sent with the TLS bytes or before them), and the client's address in it is the one the limits and the audit log
  use. Nobody else can send one: from any other address the header is not read, and TLS fails. The header and the
  TLS handshake share the connection's 10 s. A proxy's own checks (v2 `LOCAL`, v1 `UNKNOWN`) keep the proxy's
  address; HAProxy's `check` sends those and works.
- **Name the proxy's address, never a range.** A named address can claim to be any client: it can skip the
  per-address limits, or make the owner's address wait by failing logins in its name. So:
  - never a Docker network's range (`172.18.0.0/16`) or its gateway (`172.18.0.1`): Docker's own forwarding
    (`docker-proxy`: a port published on `127.0.0.1`, IPv6 clients of an IPv4-only container, a server reaching its
    own published port) brings outside clients in from the gateway's address, and they could send a header too.
    Give the proxy a fixed address on its network (Compose: `ipv4_address`) and name that;
  - hostnames are not accepted (`"traefik" is not an address or a range ...`): an address that changes on restart
    would be named for whoever gets it next;
  - the proxy must not pass on PROXY headers its own clients send: no `accept-proxy` on HAProxy's public `bind`,
    no `proxyProtocol.insecure` or wide `proxyProtocol.trustedIPs` on Traefik's public entrypoint.
  Without the PROXY protocol, every client is the proxy's address, and one stranger's failed logins make everyone
  wait (section 3).
  - HAProxy: `server srv1 kiln:15637 send-proxy-v2 check`. nginx `stream`: `proxy_protocol on;`. Both were tried
    against the daemon (`proxy_for_real`, section 15).
- **Traefik.** A TCP router with `HostSNI` and `tls.passthrough` lets many servers share one 443, by name:
  ```yaml
      labels:
        - "traefik.tcp.routers.kiln-srv1.rule=HostSNI(`srv1.example.com`)"
        - "traefik.tcp.routers.kiln-srv1.entrypoints=websecure"
        - "traefik.tcp.routers.kiln-srv1.tls.passthrough=true"
        - "traefik.tcp.services.kiln-srv1.loadbalancer.server.port=15637"
        - "traefik.tcp.services.kiln-srv1.loadbalancer.proxyprotocol.version=2"
  ```
  with Traefik given a fixed address on the shared network (`networks: {kiln: {ipv4_address: 172.18.0.10}}`) and
  `KILN_CONTROL_PROXY_FROM=172.18.0.10`, never the network's range (see above). The launcher then links
  `srv1.example.com:443`. (Traefik itself was not tried against the daemon; HAProxy and nginx were.)
- **Kilnwarden's own HTTP port** (8080) and its proxy rules are unchanged; the two do not interact.

## 8. The Docker image

**Environment**

| Variable | Default | Meaning |
|---|---|---|
| `KILN_CONTROL` | `off` | `on` starts the daemon |
| `KILN_CONTROL_PORT` | the query port | TCP port inside the container (the query port: `QUERY_PORT`, as compose publishes it, else the server file's `queryPort`, else 15637) |
| `KILN_CONTROL_BIND` | `0.0.0.0` | |
| `KILN_CONTROL_PASSWORD` / `_FILE` | none | The owner login's password, else generated once |
| `KILN_CONTROL_TLS_CERT` / `_KEY` | none | The host's own certificate |
| `KILN_CONTROL_PROXY_FROM` | none | The addresses of TCP proxies in front of the port (comma-separated; no hostnames; never a network's range or gateway); they must send the PROXY protocol (section 7). A range (`172.18.0.0/16`, anything but a `/32` or `/128`) stops the daemon at its start, with an error naming the variable |
| `KILN_CONTROL_PUBLISH` | `127.0.0.1` | Compose only: where the port is published on the host |

**State.** It lives in `/data/state/control/`, outside the server folder, so the image's backups and support reports do
not carry it:
- `auth.json` (0600): logins and verifiers, tokens' hashes;
- `tls-key.pem` (0600) and `tls-cert.pem`;
- `audit.jsonl`;
- `uploads/`.

A generated password also goes to `/data/state/control-password.txt` (0600). It is deleted when the owner changes the
password.

Mods run as the same account, so they can read these files, as they can read `admin-token` today. The account is the
boundary, as in admin-protocol.md section 1. **So an operator who adds a mod can run code that reads `auth.json`,
the TLS key and `admin-token`**: the operator's limits (section 5) hold at the protocol only. That is the owner's
choice (operators keep mod rights); a host that wants more runs the daemon as another account, or keeps its state
folder unreadable by the game's.

**Manager changes.** Today the manager runs `kilnctl run` and answers `status`, `sync`, `backup`, `update` and
`restart` on `manager.sock`. It gains:
- **The daemon.**
  - It starts `kilnctl control serve --host docker --state /data/state/control` when `KILN_CONTROL=on`, before the
    game.
  - It restarts it after a crash (1 to 60 s backoff), and after an update replaced kilnctl.
  - It stops it after the game on shutdown.
- **Held.** A `stop` from the control port stops the game and keeps it stopped.
  - The hold is in `/data/state/held.json` (`{by, at}`), so it survives a container restart: a customer's Stop means
    stopped.
  - The log says so at start, with how to clear it (`kiln-cmd start`, or Start in the launcher).
  - `kiln-cmd stop` goes through the manager too. Today it calls `kilnctl stop` directly, and the manager starts the
    game again because `RESTART_ON_EXIT=true`.
- **`manager-state.json`** holds `{state, since, held, heldBy, task, stage, message, lastExit}`, written when any of
  it changes. The daemon watches it for `host.state` and task progress.
- **New socket commands.** All are one JSON line each way, as today:
  - `state`;
  - `start {by}`, `stop {by, hold}`, `restore {name, by}`;
  - `mods_owner {dest}` and `mods_change {action, ...}`;
  - `mods_sync` (since 33.18);
  - `config_owner {file}` and `settings_locks`.

  Section 16 has them as built.
- **The banner.** The manager prints it once the daemon answers: the port, the pin (from its own TLS handshake with
  the daemon on loopback), and a generated password once, on the container's output only, never in `manager.log`.
- **Its own log, also in a file:** `/data/state/logs/manager.log` (10 MB × 3). Container logs are otherwise only in
  Docker, which the daemon cannot read.
- **Healthcheck.**
  - Held counts as healthy, so an orchestrator does not restart a container a customer stopped.
  - With the port on, the daemon must answer `GET /v1/health` on loopback.

**`/data/mods` follows the control port** (the trap from the SSH lane's report). `mods_sync.py` copies `/data/mods`
into the server at every start and on `kiln-sync`. It removes a copy whose source is gone, and copies again a source
whose copy is missing. So every unit in the server has an **origin**, from the image's own records:
- **`folder`**: `mods-sync-manifest.json` lists a source whose `destRel` is the unit (or one of its `destRels`: a
  package laid out as the game folder, a Greeneye "Universal" zip, places each of its mod folders as a unit of its own,
  since 33.18; a change to any of them changes the source, so all of them).
- **`modpack`**: the modpack sync's record lists it.
- **`kilnwarden`**: the Kilnwarden install's protected folder.
- **`kiln`**: a folder Kiln's receipt lists.
- **`server`**: anything else, placed in `/data/server` by hand. Nothing copies it back.

The daemon asks the manager (`mods_owner`), and the manager makes the change (`mods_change`), so the image's sync
stays the only writer of its manifest.

| Change | `folder` (writable) | `server` | `modpack`, `kilnwarden`, `kiln` |
|---|---|---|---|
| add or replace | written to `/data/mods/<name>` (temp name, rename; a replaced source moves to `.kiln-removed/` first), then the sync copies it | A new unit always goes to `/data/mods`. A `server` unit with the same destination is replaced in place (the manager refuses the `put` with `why: server`, and the daemon adds it with kiln-manage's local server code). | refused, with why |
| remove | source → `/data/mods/.kiln-removed/<stamp>/<name>`, then the sync removes the copy | kiln-manage's remove (into the server's mod backups, as the launcher does locally) | refused |
| off / on | source ↔ `/data/mods/.kiln-disabled/<kind path>/<name>`, then sync | Kiln's own `kiln/disabled/` | refused |
| put back | `.kiln-removed/` → `/data/mods`, then sync | from the mod backups | — |

As built (lane B):
- A switched-off `folder` unit is listed as `.kiln-disabled/<srcRel>`. Turning it on sends that path to the manager
  (`enable {src}`). Its own name works too: `mods_owner` answers `disabled: true`, and the daemon sends `enable {dest}`.
- A `remove` whose source was already gone answers `ok: true, changed: false`. That is a success: the sync removed
  the copy.
- `host.mods_removed` lists the manager's `.kiln-removed/<stamp>/<srcRel>` entries next to the `server` units' mod
  backups. A name with a `/` goes back through the manager, any other through kiln-manage's undo.
- The mod backups of `server` units live in `/data/state/kiln-data` (kiln-manage's data root for the daemon), not in
  the server folder.
- **Hand changes (since 33.18).** Before `host.mods` reads the server folder, the daemon sends `mods_sync` when
  `manager-state.json` says the manager is idle (running, stopped or held, no task): the manager syncs `/data/mods`
  if it changed since the last sync (`sourcesSig` in the manifest: names, sizes and times, the protected units and
  the sync's rules version) or a unit the manifest lists is gone from the server. A busy manager is not asked (the
  list would wait); an idle one gets 5 s, then the list is read (a longer sync finishes on its own). An image
  without the command answers "unknown command", which the daemon ignores. The launcher reads the list when the
  card opens, on its refresh button and when the window comes back to the front. What the sync copies still takes
  effect at the next start.
- Uploads are the daemon's. `put` gets the staged file's absolute path, and the staged file is deleted when the op
  ends (answered, refused, failed or cancelled). The daemon removes leftovers when it starts.
- The manager's refusal codes map to the wire's:
  - `invalid` → `invalid_argument`;
  - `not-found` → `not_found`;
  - `exists` → `conflict`;
  - `disk-full` → `disk_full` (with `need`, `free`);
  - `busy` → `busy`;
  - `io-error` → `op_failed`;
  - any other `why` (`host-folder-read-only`, `modpack`, `kilnwarden`, `kiln`, `server`) → `refused`, with the `why`.

  A manager without the new commands answers `op_failed` with `detail.why: "manager-too-old"`.

The rules behind the table:
- **Why the dot folders work.** The sync skips names that start with a dot (existing behaviour). The host sees the
  change in their own folder.
- **The source moves first.** If anything stops between the two steps, the next sync finishes the job: the manifest
  still names the old copy, and its source is gone, so the copy is removed.
- **A read-only `/data/mods`.** It is tested by a probe (`EROFS`/`EACCES`). Its `folder` units become
  `changeable: false, why: "host-folder-read-only"`, and adds are refused with the same reason. This is how a host
  keeps the list to themselves, with no new setting.
- **When a change takes effect.** Kiln mods load at the next start. The answer says so, and the launcher offers
  Restart.

**`/data/config` follows the same rule.**
- A `host.config_put` to a file that `config-sync-manifest.json` maps from `/data/config` writes the same bytes to the
  source as well. Otherwise the next start would copy the old one back.
- If `/data/config` is read-only, those files are `changeable: false`.

**`enshrouded_server.json`**
- In `env` mode the environment writes the whole file at every start: `host.settings_set` is refused.
- In `merge` mode, the keys the environment sets are `locked` (`settings_locks`); the rest is written to the server's
  file, which `merge` keeps, also while the server runs (it applies at the next start).
- In `file` mode, the write goes to `/data/config/enshrouded_server.json` (if writable), which is authoritative there.

**A pre-existing issue, not this design's.** Kiln.Admin's in-game `config_set` writes the server's copy, which the next
sync overwrites when `/data/config` has that file. The PLAN lists it as a follow-up: copy only when the source changed.

## 9. Hosts other than Docker

**A plain Linux kilnctl host** (in the plan, after Docker)
- `kilnctl control enable <name> [--port] [--bind]` writes `$XDG_STATE_HOME/kiln/control/<name>/`, prints the password
  and pin once, and installs and starts the user unit `kiln-control@<name>.service` (`kilnctl control serve <name>`,
  `Restart=always`).
- The backend:
  - start and stop: `systemctl --user start|stop kiln@<name>` when that unit is installed, else `kilnctl start|stop`;
  - restart while up: Kiln.Admin's `server_restart` (exit 75; the unit starts it again);
  - updates: `kilnctl update`;
  - backups: kilnctl's backup;
  - mods: kiln-manage's local Mods code on the server folder. There is no `/data/mods` layer here.
- The instance file gains `control_port`, which `kilnctl run` passes to the game as `KILN_CONTROL_PORT`.
- As built:
  - `kilnctl control enable` writes the unit from kilnctl itself, with `ExecStart` on the kilnctl that ran it.
  - The hold is `held.json` in the state folder. `host.stop` writes it first and `host.start` clears it.
  - `host.mods` marks units in Kiln's receipt `origin: kiln`, and all others `server`.
  - The daemon's other subcommands are `disable`, `password`, `users`, `tokens` and `status` (kilnctl.md, Control
    port).

**Windows dedicated servers** (later). `kilnctl supervise <dir> --control` runs the daemon inside the supervisor, which
already starts the server, stops it with its save and starts it again on Kiln.Admin's marker. The Windows firewall rule
is the host's step, and the docs will show it.

**Desktop games** (later, off by default). Section 1.

## 10. The launcher

**"Link a remote Kiln server"**
1. The user enters an address (`host[:port]`, port 15637 by default), a login (`owner` by default), a password and
   "Keep the password". The keyring code is the rented servers' (`rented::secret`, a new service name
   `kiln-control`).
2. The launcher connects (`control_probe`: TLS without a pin, then `/v1/health`), shows the pin and the port's state
   (the health answer has nothing else; the server's name and Kiln version come from the WebSocket `hello` after the
   sign-in), and signs in **to that pin** (`control_add`).
3. Only after a sign-in that worked, it stores the record `<data>/servers/<id>.json` (runner `control`) and
   `<data>/servers/control/<id>/connection.json` (`{host, port, user, pin, salt, kdf, name}`; `name` is the server's
   own, from `hello`). The password never goes in a file: `rented::secret::control_store()` (service `kiln-control`,
   Windows target `Kiln Launcher/control/<id>`) or the launcher's memory.

**Changes in `kiln_manage`**
- **`control::proto`:** the op and role tables, the auth file schema, SCRAM-Argon2id, the jail rules. Server and
  client share it.
- **`control::client`:**
  - rustls client with the pin check;
  - the login with the KDF floor;
  - uploads (streamed from disk, with progress) and downloads (with `Range` resume);
  - the WebSocket (sync `tungstenite`).
- **`admin::client`:** a third link kind beside `TcpLink` and `FileLink`. A TLS stream cannot be `try_clone`d, so one
  I/O thread owns the WebSocket (short read timeouts) and takes outgoing frames from a channel. The hub gets one more
  connector closure, as the SSH lane's `connect_hub` did for Docker.
- **`server::instance`:** `ServerRunner::Control`.
- **Refused for this kind:** Kiln install from the Runtime page (the image or kilnctl updates Kiln; the page offers
  "Update Kiln and the game"), create, import and delete files.

As built (lane D, launcher; the details are in [servers.md](servers.md#remote-kiln-servers-control-port)):
- The client is feature `control-client` (`control` + `admin` + rustls + sync `tungstenite`). Every connection does a
  full TLS 1.3 handshake (session resumption off, so the pin check never gets skipped); the verifier records the pin and
  refuses a different one in the handshake, and still checks the handshake signature against the pinned key. A changed
  key answers `consent_required` with `detail.{pin, was}`.
- Errors keep the port's code in `detail.portCode` (and `retryAfter`); `auth_required` (a session that ended) makes the
  launcher sign in again once from the kept password.
- The WebSocket link (`Transport::Ws`, serialized `ws`) keeps itself alive with WebSocket pings, not KAP pings, so it
  does not depend on the daemon answering KAP's `ping`; close codes 4401 and 4403 end it (the hub signs in again). A
  changed key or a refused password stops the hub's retries; a 429 makes its next try wait at least the `Retry-After`.
  A close is answered, and a shutdown waits at most 2 s.
- Ops share one kept-alive connection, not reused after 8 s idle (the daemon closes one at 10 s). One the server let
  go while idle anyway is opened again once, only when no byte of an answer came; one whose answer said
  `Connection: close` is not kept. Each address the host name resolves to is tried in turn.
- One sign-in per server at a time (the page's parallel calls and the hub share it). Calls that waited for a sign-in
  that failed get its error; they do not each try again (a wrong kept password or a server that is off would otherwise
  count one failure per call toward the port's wait). A sign-in the player asked for (a typed password, a trusted key,
  an edited connection) always runs, under the same gate. A login name that breaks the port's rule is refused before
  connecting. An op answered `{ok: false}` with 200 is a refusal.
- The launcher keeps at most 8 connections to one server open at once (the kept one, calls that overlap it, uploads,
  downloads, the WebSocket, the list's health look, first contact), shared by every client of that server (a sign-in
  again makes a new client while the old one's WebSocket may still run). The port allows a login 16 and refuses the
  17th with 503 `full`; 8 leaves room for the same login on another PC. A call past the 8 waits for a place (at most
  30 s, then `busy`, with no `status`: this launcher's own limit, not the port's).
- Of those, at most 4 are not signed in yet at once: from the TCP connect to the first answer that signed the
  connection in (a request with the session that is not 401, a login's `finish`, a download's 200 or 206, the
  WebSocket's 101; the health look and first contact never sign in). The port takes 16 unsigned connections from one
  address (section 3). A page that opens 8 calls at once, the list's look, a first contact and the hub's reconnect stay
  at 4 between them, so a reload while the last load is still going, or two or three launchers behind one NAT, still
  fit; a client test (`a_page_load_and_the_lists_look_stay_well_under_the_ports_unsigned_connections`) checks it
  against the port's own count.
- 503 `full` is the port having no place to sign the connection in (non-owners hold their 48 places, or this login
  holds its 16 from elsewhere; it closes the connection). The request did nothing, so the client tries it again on a
  new connection after 1 s and 3 s (ops, downloads, an upload before any byte of its file, the WebSocket), then the
  error stands (`detail.portCode = "full"`). Only the code says it: a `busy` that closes (an upload's 64 waiting) is
  not `full`. No released port ever answered "full" as `busy` with `Connection: close` (the port first ships with
  `full`), so the launcher keeps no path for that.
- The page's reads (the status and the cards) keep asking a full server after 2, 5, 10, 20 s and then every 30 s
  while the page is open, and show "The server is full right now ... Trying again" (a warning, not an error; the last
  status stays). A click that ends in `full` after the client's own tries says it in plain words.
- 503 `busy` that keeps the connection (this login's 64 ops in flight, the 192 of the logins that are not owners, a
  host's task under way) did nothing: the op goes again on the same connection after 0.5 s and 1.5 s, then the error
  stands. The hub's ops over the WebSocket do the same on their socket for `res{code: "busy"}` (also the socket's
  64). An upload's `busy` (64 uploads waiting for an op) is not tried again: only an op or their expiry ends it.
- `host.logs` always sends `file` (the page's pick, the game's log first); the port answers 400 `invalid_argument`
  without one.
- A connection whose login, token or session ended (section 3) gets 401 `auth_required` (with "signed out" and
  `Connection: close` when its address has no unsigned place left): the launcher signs in again once from the kept
  password; a removed login's sign-in is refused, and the page asks for the password.
- A connection the server closed before it answered is tried again after 0.5 s, then 1.5 s (under load the port lets
  connections go that have not signed in yet: section 3). That covers the login (it starts over with `login/start`),
  the probe, the list's health look, ops, downloads, and an upload before any byte of its file went out. A login with
  the kept password that is refused (`auth_failed`, no `Retry-After`) is tried once more before the page asks for the
  password: a port with 200 pending logins drops the oldest, and that one's `finish` answers `auth_failed` too. A typed
  password is not tried twice (a typo would count two failures).
- The servers list reads `/v1/health` to the pinned key, with no login (kept 4 s, 20 s without an answer); no answer,
  a changed key or `updating` shows "Open it to see".
- A changed key with no kept password: the password prompt's sign-in stops at the key, the page shows both pins, and
  "Trust it and sign in" signs in to the new pin with that typed password (kept only after it worked).
- The pin is shown whole, in groups of four, at first contact and when it changed (no short fingerprint: a few bytes
  can be matched by a made-up key).
- A keyring that refuses keeps the password in memory for this run (said as such wherever a password is kept: link,
  edit, password prompt, trusting a changed key with a typed password, one's own new password), not a failed link.
- The pages say these in plain words: no answer, too slow, not a control port, 429 (the `Retry-After` wait, in
  minutes from 2 minutes on: "too many logins from this network" can ask for longer than a failed login's wait; the
  page does not retry by itself), a server with no place left (`full`: the launcher already waited and tried again),
  503 `busy` (after the launcher tried again), 409 `conflict` (a token name in use is said as such), 409 `refused` from `host.user_add` and
  `host.token_add` (256 logins or 256 tokens), a 400 while an upload's file was going out (under 16 KiB a minute, or
  broken off, or the connection broke with no answer: the client marks it `detail.upload = "broke"`), a 401 "signed
  out" while it was going out (its login removed, its password changed, its session ended: `detail.upload =
  "signedOut"`; the port kept nothing, and the launcher does not send the file again on its own), a download whose body
  ended early (the port cuts one within a second of its login going, or the line broke: `detail.download = "cut"`
  with `at` and `total`; the part file stays and the next try resumes it; nothing tries again on its own) and
  `auth_required` (signed out).
- The audit list is newest first by `at` (a line the port held back is written later with its own, older time). Next
  to a line: `suppressed: n` (failed sign-ins of anyone the port did not write one by one) and `unlisted: n` (that
  caller's own refused calls and sign-ins left out before it), in their own words. Its args show on one line as the port
  cut them (strings ending in `…`, arrays with a `"… n more"` item, objects with a `"…": n` key, `{"bytes": n}` for
  args over 4 KiB), cut to 160 characters on the page and whole on hover. The run log is offered to operators and the
  owner only (the `logs` area rule). Made passwords use the alphabet of section 3.
- Uploads send `Expect: 100-continue` and wait up to 3 s for the go-ahead, so a refusal (no room, too large, not
  allowed, signed out) arrives before any byte of the file; a server that says nothing gets the file anyway.
- Long ops are followed with `host.task_get` once a second (not the `host.tasks` topic).
- A Library entry goes to `host.mods_add` as one upload: a plugin's DLL, a packaged mod's `.kiln`, else a zip of its
  folder whose one top folder is the mod id.

**What the launcher sends and reads.** Rows marked "core" are the daemon's own answers (lane A's `core_op`); the others
are what the host backends answer:

| Op | Sends | Reads |
|---|---|---|
| `host.status` | | `{kind, state, since?, held, heldBy?, game: {up, build?, kiln?, players?}, image?: {tag?, kiln?}, control: {version, user, role}, lastExit?}` (`lastExit` a number or `{code, at, reason}`) |
| `host.start` | | `{task}` |
| `host.stop`, `host.restart` | `{seconds, message?}` (the countdown; 0 = now) | `{task}` |
| `host.update` | `{dryRun?}` | `{task}`; the task's `result` is shown as text |
| `host.logs` | `{file: game\|kiln\|manager\|run, lines}` | `{file, lines: [string], size}` |
| `host.mods` | | `[{unit, id, name, version, kind, enabled, origin: folder\|server\|modpack\|kilnwarden\|kiln, changeable, why?, sha256?, bytes?}]` |
| `host.mods_add` | `{upload, name}` | `{task}` or `{ok, changed, restart}` |
| `host.mods_set_enabled` | `{unit, on}` | `{ok, changed, restart}` |
| `host.mods_remove` | `{unit}` | `{ok, changed, restart}` |
| `host.mods_removed` | | `[{name, unit, at, origin}]` |
| `host.mods_put_back` | `{name}` | `{ok, changed, restart}` |
| `host.settings_get` | | `{settings, locked: [path], mode}` |
| `host.settings_set` | `{path, value}` (one call per changed key) | |
| `host.backups` | | `[{name, at, reason, gameBuild, kiln, bytes, sha256}]` |
| `host.backup_create` | `{reason: "launcher"}` | `{task}` |
| `host.backup_restore` | `{name}` | `{task}` |
| `host.backup_import` | `{upload, name}` | |
| `host.backup_delete` | `{name}` | |
| `host.task_get` | `{id}` | `{id, kind, state, stage, progress (0 to 1), message, result, by, started, ended}` |
| `host.users` (core) | | `{users: [{name, role, origin, created, changed}]}` |
| `host.user_add` (core) | `{name, role, verifier}` | `{user: {name, role}}` |
| `host.user_set_verifier` (core) | `{name, verifier}` | `{changed}` |
| `host.user_remove` (core) | `{name}` | `{removed}` |
| `host.tokens` (core) | | `{tokens: [{id, name, role, created, lastUsed?}]}` |
| `host.token_add` (core) | `{name, role}` | `{token, id, name, role, created}` (`token` shown once) |
| `host.token_remove` (core) | `{id}` | `{removed}` |
| `host.audit` (core) | `{limit: 50}` | `{entries: [{at, user, role, ip, op, args, ok, code?, ms, suppressed?, unlisted?}]}`, oldest first in the file (not strictly by `at`) |

Downloads: `GET /v1/download/backups/<name>` (`Range: bytes=<n>-` to resume a `.part`; 416, or a 206 from another
offset, starts over).

**Pages** (`ControlLink.tsx`, `ControlServer.tsx`, `ControlCards.tsx`, `controlApi.ts`). They follow the SSH lane's WIP
(`DockerServer.tsx`, `dockerApi.ts`, transport-agnostic):
- status card, Start (when stopped)/Stop/Restart with the world-save wording, logs (game, Kiln; run for operators;
  manager for the owner);
- Updates card; admin pages through the hub;
- a Mods card: origin and why, add from the Library or a drop, remove, on/off, put back;
- Backups (list, create, restore, download, import);
- Settings, with locked keys marked;
- an Access card (owner): logins, roles, change password, tokens.

**"Open web panel"** (Kilnwarden) for an owner login works later through the existing one-time login (`login_mint`
relayed) when the panel has a public address. Section 12.

## 11. Failure cases

| Case | What happens |
|---|---|
| Wrong password | 401 `auth_failed`, in the same time as a good one; the address's wait grows; audit line |
| Changed certificate | The launcher stops before signing in and asks the user (section 4) |
| A man in the middle at first contact | The login fails (channel binding). The client's KDF floor plus generated passwords keep an offline guess from one proof impractical. |
| TLS-terminating proxy | The login fails; use TCP passthrough (section 7) |
| TCP proxy without the PROXY protocol | Every client counts as the proxy's address: one client's failed logins make everyone wait. Turn on the PROXY protocol and set `KILN_CONTROL_PROXY_FROM` (section 7) |
| A named proxy sends no PROXY header | Its connections are dropped before TLS |
| `KILN_CONTROL_PROXY_FROM` names a network's range or its gateway | Clients Docker forwards from the gateway could claim any address (skip the limits, make the owner's address wait); name the proxy's one address (section 7). A range is refused at the start; a gateway's single address cannot be told apart and stays the host's care |
| All 64 connections taken | A newcomer takes the place of the oldest unsigned connection of the busiest address in the busiest site, or is dropped when nobody holds more than it; signed-in connections are never taken |
| A login has 16 connections open | Its 17th gets 503 `full`; the others keep working |
| Logins that are not owners hold 48 connections | The next non-owner sign-in gets 503 `full` "the server is full; try again"; owners still sign in |
| A login or token is removed (or a session ends) while its connections are open | Each counts as unsigned at its next request: 60 s to sign in again, and a newcomer may take its place |
| A login has 64 ops in flight, or those that are not owners 192 | The next one answers `busy`; owners' ops still go through |
| Many sites start logins at once | Each site spends its own starts; the owner's first start is never refused for others' |
| A client stops reading | Its connection closes after 60 s without progress |
| A login or token is removed during a transfer | The upload answers 401 `auth_required` "signed out" within a minute; the download is cut within a second |
| Many networks at once (a botnet: hundreds of /24s or /48s) | Logins slow down while it lasts; the firewall's job (section 3, "What the port cannot do alone") |
| Game down | Kiln.Admin's ops are not in `ready.ops`; a relayed op answers `game_down` |
| Game stops during a request | Relayed requests in flight answer `shutting_down`; clients get `bye{game_down}` and reconnect |
| Daemon crashes | The manager starts it again; the game keeps running; the launcher signs in again (kept password, else it asks) |
| An older Kiln.Admin holds the port | The daemon retries every 10 s and logs why; the next game start fixes it |
| Disk nearly full | Uploads and writes answer 507 `disk_full` with need/free; nothing changed |
| `/data/mods` read-only | Folder units are listed with `changeable: false` and why |
| Upload breaks off | The upload is dropped; nothing changed; downloads resume with `Range` |
| Restore while players are on | Countdown notices, safety backup, stop, restore, start |
| Update of an unverified game build | The task ends `held` with the manager's notes; the server keeps running |
| Host stops the container | Nothing answers (expected); a hold persists |
| Customer stops, host reboots | The server stays held; the log says how to start it |

## 12. Kilnwarden

**Recommendation: it stays as it is.** It has its own port, accounts with two-factor and Steam/Discord sign-in, its
hosted relay (`*.kiln.nexus`) and its reverse-proxy rules. Its users are people in a browser, and the control port's
users are the launcher and scripts.

Two points where they meet:
- **Later:** "Open web panel" for a server linked by its control port, owner login only, through the existing one-time
  login. An operator never gets it, because a redeemed login is Kilnwarden's owner.
- **Docker:** the image keeps installing Kilnwarden with `KILNWARDEN_ENABLED`. A host may run both; they share nothing
  but Kiln.Admin, which allows 4 connections. The daemon uses one; Kilnwarden and a local launcher use the rest.

## 13. Crates

The workspace already locks the crates the daemon needs:
- hyper 1.12 and hyper-util (kiln-cli, the launcher);
- tokio-rustls 0.26 (through reqwest);
- rustls 0.23 with ring (kiln-manage);
- argon2 0.6 (through ssh-key).

New: `tokio-tungstenite`/`tungstenite` and `rcgen` (ring backend). All are pure Rust with ring. No aws-lc means the
Windows cross build needs no CMake or NASM, as with the rented features.

rustls 0.23 exports keying material on both `ServerConnection` and `ClientConnection`. The first test of lane A proves
that both sides get the same `cb` and that a relay does not.

## 14. Owner decisions

1. **On or off by default** (Docker image, kilnctl).
   - **Recommended: off.** Turning it on is two lines in `.env`, where the host already edits the port line. On by
     default would put a new listener on every container whose host publishes ports broadly, or uses host networking.
2. **Tokens for scripts and panels.** These are bearers, used with the pin.
   - **Recommended: yes**, made by the owner only, scoped by role, removable. curl, panels and home-automation tools
     cannot do the SCRAM login.
   - Without tokens, scripts must implement the login.
3. **Kilnwarden.**
   - **Recommended: it stays separate** (section 12).
   - The alternative is that the control port replaces Kilnwarden's server-side sign-in, a much larger change for
     browsers.

These are defaults the owner may change in one line, and need no decision:
- an operator may update Kiln and the game (under the image's hold rule);
- an operator keeps mod rights (12-14), and so can run code on the server (section 5);
- a host-chosen password needs at least 12 characters;
- a customer's Stop survives a container restart.

## 15. Code (lane A)

`crates/kiln-manage/src/control/`. The module already held the `kiln/control` folder client; that code stays in
`mod.rs`, and the port's parts are submodules:

| Feature | Module | What |
|---|---|---|
| `control` | `proto` | The wire contract both sides use: paths, `LoginStart`/`LoginChallenge`/`LoginFinish`/`LoginOk`, `Kdf` (floor and ceiling), `Verifier`, `ErrorBody` and codes, `Health`, `HostState`, `Role`, the op, topic and area tables with their checks, `WsHello`/`WsReady`, the pin (`pin_of_cert`, `pin_of_spki`) |
| `control` | `scram` | SCRAM-Argon2id: `ClientLogin` (the client's half, with the floor and the channel binding checks), `server_check`, `server_signature`, `make_verifier`/`new_verifier` |
| `control` | `auth_store` | `auth.json` (schema/control-auth.schema.json): logins, tokens, the secret; `apply_env_password`, `ensure_owner`, `generate_password`, `write_private` |
| `control` | `jail` | `check_rel`, `Jail` (open, write), `DiskGuard` |
| `control-server` | `server` | `Config`, `init_state`, `Server::bind`/`serve`/`spawn`; the traits `HostOps` and `Relay` for lane B; `tls`, `http` (`WriteDeadline`: a write that makes no progress for `LimitsConfig::write_stall` fails), `session`, `limits` (`LimitsConfig` with `owner_reserved`, `write_stall`, `ops_per_login` and `ops_others`; `IpKey` with `V4Site`, `embedded_v4`; `SiteRate::new(per_s, total, burst)`, the fair share of login starts; `ConnGuard::signed_in(principal, owner)` refusing with `SignInRefused::{LoginFull, OthersFull, Evicted}` (503 `full`), `ConnGuard::signed_out`; `OpSlots`/`OpsFull`), `session` (`PendingLogins::room`), `proxy` (the PROXY protocol; `proxy::parse_list` reads `KILN_CONTROL_PROXY_FROM` into `Config::proxy_from`; lane B treats its `Err` as a start error), `audit` (`args_for_log`, `Audit::flush`), `files`, `ws`; `Core::cred_in_use` for transfers; `stub::StubHost` for tests |

Tests: `cargo test -p kiln-manage --features control-server --lib control::`. `control::server::tests::proxy_for_real`
is ignored: it needs Docker on Linux and runs real nginx (v1) and HAProxy (v2, with a TLV and health checks)
containers in front of the daemon (`-- --ignored`).

Test vector: `schema/fixtures/control/scram.json`, made by an independent implementation (Python `cryptography`).

## 16. Code (lane C: the Docker image)

`docker/server/scripts/kiln_docker/`:

| Module | What |
|---|---|
| `control.py` | `KILN_CONTROL_*` → `ControlSettings` (errors never quote a secret); the daemon's command and environment; the game's environment; the pin (SHA-256 of the SPKI); the loopback `GET /v1/health` probe (TLS 1.3); `ControlDaemon`: started before the game, 1 s backoff doubling to 60 s (back to 1 s after a minute up), restarted for a new kilnctl or new settings, stopped after the game, the banner. A new kilnctl from an update asked over the socket restarts it 5 s after the answer, not under it (lane E review) |
| `manager.py` | The hold, `manager-state.json`, the socket commands, restore, `mods_change`, `manager.log`, `kiln-cmd start`, `stop` and `state`. The socket takes a thread per connection (at most 32); `state`, `mods_owner`, `config_owner` and `settings_locks` answer at once, also during an update; the others wait their turn on the main loop (up to 6 h) |
| `mods_sync.py` | `mod_owner` (origins), `change_mods`, `source_dests`, `mods_in_sync`; packages laid out as the game folder (`game_layout`); the modpack sync records its `units` |
| `config_sync.py` | `config_owner`, `settings_locks` |
| `healthcheck.py` | Held is healthy; with the port on, the daemon must answer |
| `updater.py` | Stages for `manager-state.json`: `check`, `stop`, `backup`, `steamcmd`, `kiln`, `packs`, `start`. An update that fails after it stopped a running server (the stop included) starts it again (stage `start`) on what it had, and still fails with its error (found end to end, lane E). The start after an update, failed or not, is skipped while the container stops or a hold is set |
| `common.py` | The log file (0600, 10 MB × 3) and `console_only` |

**Starting the daemon (for lane B)**
- **Command:** `kilnctl control serve --host docker --state /data/state/control`, in its own session, stdin
  `/dev/null`. The manager first runs `kilnctl control serve --help`. A non-zero exit means an older Kiln: the
  manager logs that once and does not start the daemon, and the healthcheck stays unhealthy while `KILN_CONTROL=on`.
- **Environment:** the manager's, with the `/data` layout (`DATA_DIR`, `SERVER_DIR`, `MODS_DIR`, `CONFIG_DIR`,
  `BACKUP_DIR`, `PREFIX_DIR`, `STATE_DIR`) and the control variables resolved:
  - `KILN_CONTROL=on`;
  - `KILN_CONTROL_PORT` (a number; the query port when unset) and `KILN_CONTROL_BIND` (an address);
  - `KILN_CONTROL_PASSWORD`, also when it came from `_FILE` (which is dropped);
  - `KILN_CONTROL_TLS_CERT` and `_KEY` (both or neither, both files);
  - `KILN_CONTROL_PROXY_FROM`, only when not blank. Hostnames are refused before the start, and a range only warns.

  Settings the image refuses keep the daemon stopped, and the log says why.
- **The password file:** `Config.password_file` is `$STATE_DIR/control-password.txt`. The daemon must not print the
  password itself: the manager shows a new or changed file once, on stdout only.
- **Ready:** the manager waits up to 10 s for `GET /v1/health` before it starts the game, and takes the pin from that
  handshake.
- **Paths:** `$STATE_DIR/manager.sock`, `manager-state.json`, `held.json` and `logs/manager.log`. Uploads are in
  `$STATE_DIR/control/uploads/`.
- **The game's environment:** `KILN_CONTROL_PORT` while the port is on (Kiln.Admin skips it), and never
  `KILN_CONTROL_PASSWORD*`. No other child of the manager gets the password either (kilnctl's `stop`, `preflight`
  and `status`, the healthcheck's `kilnctl status`, steamcmd, wine): only the daemon.

**The socket as built.** One JSON line each way. Every answer has `ok`, and a refusal has `error` and, when the manager
knows it, a `why` code:
- `invalid`: a request that is not one line holding a JSON object, one longer than 64 KiB, an unknown command (its
  `error` starts `unknown command`, which the daemon reads as an older image), a path the jail rules refuse (`..`,
  absolute, `\`, ...), a `hold` that is not a boolean, or a `restore` name that is not one of the image's backups;
- `not-found`: a `restore` archive that is not there;
- `busy`: 32 connections at once, or a command still waiting after 6 h.

The socket file is 0600 from its creation (the umask is set around the bind), so only the server's account (the
daemon, `kiln-cmd`, and the game: the account is the boundary, section 8) and root can connect.

| Command | Answer |
|---|---|
| `state` | `{ok, state, since, held, heldBy, task, stage, message, lastExit}` |
| `start {by}` | Clears a hold and starts: `{ok, message, state}` |
| `stop {by, hold}` | `hold` is true unless `false` is sent (anything but a boolean is refused). The hold is written before the stop: `{ok, held, message, state}` |
| `restart {by}` | Clears a hold, stops if running, starts |
| `update {dryRun, by}`, `backup {reason, by}` | As before. Any request that fails answers `{ok: false, error}` and `manager.log` gets the error too (lane E). An update that brings a new kilnctl answers first: the daemon that asked restarts on it 5 s after the answer (`CONTROL_RESTART_GRACE_S`), so the update's task ends `done` or `failed` on that daemon and a launcher following it reads how it went; then everyone is signed out and signs in again (lane E review) |
| `restore {name, by}` | `name`: an archive in `/data/backups` with the image's backup name. A safety backup (`pre-restore`; pruning waits until after), stop, restore, start unless held: `{ok, restored, safety, started, error?}` |
| `mods_owner {dest}` | `{ok, dest, origin, src, srcRel, writable, why, exists, disabled}`. `dest` is relative to the server folder. `src` is absolute in the container and `srcRel` relative to `/data/mods` (`folder` units only). A `folder` unit switched off (no copy in the server, its source in `.kiln-disabled`) answers `disabled: true`, and its `srcRel` is relative to `.kiln-disabled` (what `enable` takes). The wire's `changeable` is `writable` |
| `mods_change {action, src?, dest?, upload?, name?, by}` | `{ok, action, changed, synced, why, ...}` (below) |
| `mods_sync` | Since 33.18. Waits its turn on the main loop. The mods sync when `/data/mods` changed since the last one (or a unit it placed is gone): `{ok, changed, synced, removed, skipped, leftOut}`; `changed: false` when nothing was read or written. A sync that failed (a link in `/data/mods`, a name the sync refuses) is not run again until the folder changes: `{ok: false, changed: false, error}` meanwhile |
| `config_owner {file}` | `{ok, file, origin, src, srcRel, writable, why, exists}`. `origin` is `config` or `server`, and `file` is relative to the server folder. For `config`, the daemon writes `src` and the server's copy |
| `settings_locks` | `{ok, mode, locked}` with dotted paths: `name`, `gameSettings.playerHealthFactor`, `userGroups.1.password`, or `userGroups` when `USER_GROUPS` sets all of them |

`mods_change`:
- **`remove` and `disable`** take `dest` (a `folder` unit; any other origin is refused with that origin as `why`) or
  `src` (relative to `/data/mods`; the unit the sync made from it must be a `folder` unit too, else the same refusal).
  - They answer `removed: "<stamp>/<srcRel>"` or `disabled: "<srcRel>"`.
  - Disabling over an older switched-off copy moves that copy to `.kiln-removed` (`replaced`).
  - A unit switched off already: `disable` answers `exists`, `remove` answers `not-found` (switch it on first).
  - If the source is already gone, the answer has `changed: false`, and the sync still runs.
- **`enable`** takes `src` relative to `.kiln-disabled`, or `dest` (the unit, as `mods_owner` answered it).
  **`put_back {name}`** takes the `removed` value. Both refuse with `exists` while the target is there.
- **What comes back must not take another owner's unit.** Before `enable` or `put_back` moves a source back, the
  manager works out the unit it makes. It refuses with that origin as `why` when the unit is a `modpack`,
  `kilnwarden` or `kiln` unit, with `server` when the server folder holds that unit and nothing in `/data/mods` made
  it, and with `exists` when another `/data/mods` source makes it. The sync would otherwise copy over it.
- **`put {upload, name, dest?}`:**
  - `upload` is the absolute path of the daemon's file in `/data/state/control/uploads/`. The manager copies it, and
    never moves or deletes it.
  - `name` is one `.kiln`, `.zip` or `.dll` file name.
  - The unit it makes must not be a `modpack`, `kilnwarden` or `kiln` unit.
  - **A `server` unit is refused** with `why: "server"` and the unit as `dest`, when the server folder holds that unit
    and nothing in `/data/mods` made it. Section 8's table: the daemon replaces it in place with kiln-manage's local
    server code (into the mod backups). A new unit, which nothing holds yet, is always written to `/data/mods`.
  - Before the new file goes in, these move into one `.kiln-removed/<stamp>/`: a source with the same name, the source
    of the unit the upload makes (also a switched-off one in `.kiln-disabled`), and the source of `dest` when that is
    a `folder` unit.
  - If something fails half way (a full disk), what moved aside moves back, and the answer says why.
  - The answer has `dest`, `src` and `replaced`; `dests` too when the upload makes several units (a package laid out
    as the game folder; also in the answers of `remove`/`disable` by `src`, `enable` and `put_back`).
  - The disk guard is section 6's: twice the upload, plus 2 GiB, plus the save folder.
  - A `.kiln-tmp-*` folder older than an hour (a put the manager did not finish) is deleted at the next put.
- **`why` codes:** `host-folder-read-only`, `modpack`, `kilnwarden`, `kiln`, `server`, `invalid`, `not-found`,
  `exists`, `disk-full` (with `detail: {need, free}` from the guard; without it when the disk filled during the
  change), `io-error` (another I/O failure; `error` has the system's words) and `busy`.
- **A sync that fails after the move** answers `synced: false` with `syncError`, and the next start finishes the job.
- **`server` units** are lane B's (kiln-manage's local server code). The manager never changes them.

**Other differences from sections 7 and 8**
- Compose passes `KILN_CONTROL`, `KILN_CONTROL_PORT` and `KILN_CONTROL_PROXY_FROM`; the ports line follows
  `KILN_CONTROL_PORT` (section 7).
- When loopback is in `KILN_CONTROL_PROXY_FROM` (a proxy in the same network namespace), the healthcheck's probe
  sends a PROXY v1 header, so the daemon accepts it.
- `kiln-cmd stop` without the manager (its socket gone) still calls `kilnctl stop`.

Tests: `python3 -m unittest discover -s docker/server/tests` (`test_control.py`, `test_manager_control.py`,
`test_mods_control.py`). Kiln.Admin's port: `Kiln.Admin.Tests` `ControlPortTests`.

## 17. Code (lane B)

`crates/kiln-manage/src/control/server/`, feature `control-server` (which now pulls in `admin`, `server` and
`tokio/signal`):

| Module | What |
|---|---|
| `relay` | `KapRelay::spawn(RelayConfig, locate)`: the one KAP/1 upstream (handshake, remap, queue, a sent request's place held until its answer, refcounted subscriptions, replay of `state`/`metrics`, `shutting_down`/`game_down`), `attribute` (by, source, level cap), the wait budgets (`MAX_WAIT_MS`), `RelayConfig::check_room(&LimitsConfig)` |
| `tasks` | `Tasks`: long host ops (`start(kind, by, exclusive, f)`, one exclusive task at a time, else 503 `busy`), `TaskHandle::stage`, the `host.tasks` topic; the running tasks and the newest 100 finished ones are kept |
| `logs` | `tail` (the last lines, at most 5000), `Followers`: `host.log.<file>` pushes, following a log across restarts (a truncated or replaced file is read from its start) |
| `host` | `Backend` (one trait per host kind), `Host<B>`: `HostOps` for lane A, the poll loop behind `host.state`, every `host.*` op, the stop countdown over KAP `broadcast`, restart through `server_restart` |
| `host::docker` | `Docker`: the image's folders (`DockerPaths::from_env`), the manager socket (`state`, `start`, `stop`, `restore`, `update`, `mods_owner`, `mods_change`, `mods_sync`, `config_owner`, `settings_locks`), the refusal map, backups (list, import, delete); the archive checks both backends share (`check_archive`, `check_backup_upload`: the tar listing read strictly, the allowlisted layout, the caps, the unpacked size) |
| `host::kilnctl` | `Kilnctl`: systemd user units or `kilnctl start/stop/update`, `held.json`, kilnctl backups, mods through `host::local` |
| `host::local` | kiln-manage's server mod code (`manage::remove/switch/undo/backups`, `add::add_with`) behind the backends, `Consent` |
| `ops` | the settings and config ops shared by both backends (`settings_get` with redaction, `settings_set`, `config_files`, `config_get`, `config_put`) |
| `daemon` | `Env` (the `KILN_CONTROL_*` variables; a bad value is a start error), `serve`, `serve_docker`, `serve_kilnctl`, `kilnctl_state` |

`runner/kilnctl/src/control.rs` is `kilnctl control …`, and `runner/systemd/kiln-control@.service` is the unit.
`server::instance` holds `control_port` (`set_control_port`), and `server::run` passes it as `KILN_CONTROL_PORT`.

Tests:
- `cargo test -p kiln-manage -p kilnctl --features kiln-manage/control-server --lib --bins -- control:: server::instance:: server::run::`.
- `control::server::tests::relay` runs a mock Kiln.Admin over TCP behind the real relay and the real port. It covers
  out-of-order answers, a stop mid-request, attribution, shared subscriptions, and the op slots against the relay's
  queue.
- `control::server::tests::hosts` drives a Docker backend with a fake manager socket through the port.
- `host::docker::tests` and `host::kilnctl::tests` cover the backends with fake programs.
