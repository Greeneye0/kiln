# Docker Dedicated Server

Run a Kiln-modded Enshrouded dedicated server in Docker with coordinated SteamCMD/Kiln updates, safe mod/config syncing, atomic backups, and opt-in Kilnwarden.

- Image: `registry.frostdev.io/kiln/server:latest`
- Tags: `latest`, `dev`, `beta`, and pinned release tags such as `0.2.0-dev.32.33`
- Base stack: Ubuntu 24.04, SteamCMD, pinned `GE-Proton11-11` Wine (`Graphics=null`), [`kilnctl`](kilnctl.md), and the Kiln server runtime
- Wine comes unmodified from [GE-Proton11-11](https://github.com/GloriousEggroll/proton-ge-custom/tree/GE-Proton11-11), which has its source and build steps (LGPL 2.1 or later). Parts that a server without graphics doesn't need are left out. The image says the same in `/usr/share/doc/ge-proton/README`

Enshrouded's own game files (`enshrouded_server.exe` and `.kfc`) are never baked into the container image. SteamCMD downloads and updates app `2278520` inside your persistent `/data` mount at runtime.

## Quick start (Docker Compose)

Copy [`docker/server/compose.yml`](../../docker/server/compose.yml) and [`docker/server/.env.example`](../../docker/server/.env.example) into a folder on your host:

```bash
cp docker/server/compose.yml compose.yml
cp docker/server/.env.example .env
mkdir -p data
docker compose up -d
docker compose logs -f
```

On first start, the container:

1. Drops root privileges to `PUID:PGID` (default `1000:1000`) via `gosu`. Any non-zero UID/GID works, also one that already belongs to an account in the image (such as `games` `5:60` or `nobody` `65534:65534`): the account with that UID gets the writable home `/data/state/home` (`gosu` sets `HOME` from `/etc/passwd`, and SteamCMD writes under `HOME`), and a free UID becomes a `kiln` account. `0` is refused. Images before Kiln 0.2.0-dev.33.1 left such an account's home as it was (`/usr/games`), so SteamCMD stopped with `Failed to install app '2278520' (Missing configuration)` or `(Missing file permissions)`. The container edits `/etc/passwd` when it starts as root, so a read-only root filesystem is not supported.
2. Checks Kiln's release feed and build packs, then installs Enshrouded (`2278520`) via SteamCMD into `/data/server`.
3. Deploys Kiln into `/data/server`, initializes the headless Wine prefix in `/data/prefix`, and runs `kilnctl preflight`.
4. Syncs `/data/config`, `/data/mods`, any configured modpack, and optional Kilnwarden.
5. Starts the server via `kilnctl run` on UDP port `15637` (`QUERY_PORT`, which Enshrouded uses for both game traffic and server queries).

## Volume layout

Mount a single `./data:/data` volume, or mount individual subdirectories under `/data`:

| Container path | Purpose |
|---|---|
| `/data/server` | SteamCMD install of app `2278520`, Kiln runtime, `savegame/`, and `logs/` |
| `/data/mods` | Drop `.kiln` packages, `.zip` archives, or unpacked mod folders here |
| `/data/config` | Optional `enshrouded_server.json`, `kiln.json`, or per-mod config files |
| `/data/backups` | Timestamped `.tar.zst` (or `.tar.gz`) archives + `.manifest.json` metadata |
| `/data/prefix` | Persistent headless Wine prefix (initialized automatically) |
| `/data/state` | Sync manifests, staged Kiln downloads, manager socket and log (`logs/manager.log`), the hold (`held.json`), the control port's state (`control/`), and generated credentials |

### Dropping mods and configs without exposing `/data/server`

You can expose `/data/mods` and `/data/config` over SFTP/SMB separately from `/data/server`:

- Supported entries in `/data/mods`: `.kiln` files, mod `.zip` archives (including zips wrapping a single `.kiln`, `kiln.mod.json`, `mod.json`, `native.json`, `pack.toml`, or `.dll` plugins), unpacked mod folders, or explicit kind subfolders (`kiln/`, `native/`, `plugins/`, `eml/`, `emf/`, `greeneye/`, `shroudforge/`, `flame/`, `shroudtopia/`, `enshwick/`, `set/`, `shroudlink/`, `ember/`). Inside a kind subfolder, the game folder's own mod folders count too: `kiln/mods/<mod>/`, `kiln/native/<mod>/`, `kiln/plugins/<file>.dll`, `emf/mods/<mod>/`, `ember/mods/<mod>/`.
- A `mod.json` mod goes where its DLL says: a DLL exporting `GreeneyeModStart` is a Greeneye Loader mod (`greeneye/<mod>/`, where kiln-greeneye reads it), one exporting `emf_mod_load` an EMF mod (`emf/mods/<mod>/`). Without such a DLL, `"emf": <version>`, `"loader": "emf"` or a `"main"` Lua file (an EMF Lua mod) makes it EMF's, `"loader": "greeneye"` Greeneye's.
- EMF mods (since 0.2.0-dev.33.40; before, they could be left out without a word): a mod whose `mod.json` starts it off (`"enabled": false`) is switched on, unless `kiln/config/emf/<id>.ini` or `emf/config/<id>.ini` already has a switch for it. A mod that says `"side": "client"` in its `mod.json` stays off the server.
- **Packages laid out as the game folder** (Greeneye's "Universal" zips: `dbgcore.dll`, `greeneye/<mod>/`, `kiln/mods/<mod>-controls/`, readmes), as a zip, a zip with one top folder or an unpacked folder: each mod folder in it goes where its path says (`greeneye/<mod>/`, `kiln/mods/<mod>/`, ...). Left out, with a line in the log: parts made for the game client only (a `"side": "client"` manifest), Greeneye Loader itself (`dbgcore.dll`: Kiln runs Greeneye mods with kiln-greeneye, so no second loader goes on the server), and readmes and other loose files. A Greeneye Loader DLL dropped on its own is skipped the same way. Removing, switching off or replacing the package changes all of its mods.
- Manifest tracking removes mods from `/data/server` when you delete them from `/data/mods`. Symlinks and zip path traversals are rejected.
- Files in `/data/config` sync into `/data/server/kiln/` (`kiln.json` maps to `kiln/kiln.json`; other files map under `kiln/config/`). Deleting a config from `/data/config` removes only files managed by the config syncer and never deletes `kiln/kiln.json` or `kiln/data/` world saves.

## Coordinated updates (SteamCMD + Kiln)

Game patches often change native offsets before Kiln finishes testing build support. By default (`KILN_HOLD_UNSUPPORTED_GAME_UPDATE=true`):

1. The container checks Kiln's update feed (`frostdev.io/kiln/status/feed.json`) and build packs (`downloads/packs/index.json`) first, updating `kilnctl`, the Kiln runtime, and build packs whenever a newer release exists. Running `kilnctl` in the container uses the updated binary automatically, and when the container image itself is older than the installed Kiln the log warns once so you know to pull a newer image for Wine and container script updates. A Kiln an install left partly installed (it stopped before it finished, or the container stopped while it ran) is installed again even at the same version: `kilnctl run` does not start such a folder. Without the feed (offline), with `UPDATE_ON_START=false` (then nothing else is checked or updated), and when the channel's release is older than it (a pinned `KILN_VERSION` is installed as asked), it is installed again at the version it had, from the bundles the image has at hand (staged under `/data/state/kiln/bundles` or baked in); a newer one when that version is not at hand, never an older one. `KILN_ENABLE=false` starts the server without Kiln, and the partly installed Kiln does not keep it from starting.
2. It queries SteamCMD (`+app_info_print 2278520 +quit`) for the public branch `buildid` without touching live game files.
3. If the remote Steam `buildid` matches a verified build in Kiln's server build support or published build packs:
   - stops the running server cleanly (if running),
   - creates a pre-update backup (`BACKUP_BEFORE_UPDATE=true`),
   - runs SteamCMD `app_update 2278520 validate`,
   - runs `kilnctl deploy`, `kilnctl build-packs`, and `kilnctl preflight`, then starts back up.
4. If the new Steam `buildid` does not have verified Kiln support yet and `KILN_HOLD_UNSUPPORTED_GAME_UPDATE=true`:
   - the Enshrouded game update is held,
   - a warning is logged with the local build ID and pending Steam build ID,
   - the server keeps running safely on the current working modded build and retries automatically on the next update check (`UPDATE_CRON` / `UPDATE_CHECK_INTERVAL_MIN` / restart).

On a brand-new empty `/data` mount with no local `enshrouded_server.exe`, initial installation always runs cleanly and logs if build support is still pending. To intentionally override the hold on an existing server, set `KILN_HOLD_UNSUPPORTED_GAME_UPDATE=false` or `ALLOW_UNVERIFIED_GAME_BUILD=true` (when `KILN_POLICY` is unset, `ALLOW_UNVERIFIED_GAME_BUILD=true` also sets `policy = "any"` in the generated `kilnctl` instance config).

## Server configuration (`enshrouded_server.json`)

`SERVER_CONFIG_MODE` controls how `/data/server/enshrouded_server.json` is managed:

- `merge` (default): keeps existing settings edited in-game or via Kilnwarden, merges `/data/config/enshrouded_server.json` whenever you edit it, and applies any explicit environment variables (`SERVER_NAME`, `SERVER_IP`, `SERVER_SLOT_COUNT`, `QUERY_PORT`, `SERVER_PASSWORD`, `USER_GROUPS`, `GAME_SETTINGS_*`).
- `env`: regenerates managed keys from environment variables on every start while preserving unmanaged fields.
- `file`: treats `/data/config/enshrouded_server.json` as authoritative and leaves it completely untouched by environment variables.

Enshrouded dedicated servers use a single UDP port (`queryPort`, default `15637`) for both player connections and Steam/A2S server queries. Set `QUERY_PORT` to change both the Compose UDP port mapping and `queryPort` in `enshrouded_server.json` (there is no separate `GAME_PORT` / `15636` port in Enshrouded or in this image).

### User groups and game settings via env

- `SERVER_PASSWORD`: sets the password on the `Friend` group (and creates standard `Admin`/`Friend`/`Guest`/`Visitor` groups on first run if missing).
- `USER_GROUPS`: optional JSON array to replace `userGroups` directly.
- `GAME_SETTINGS_PRESET`: `Default`, `Relaxed`, `Hard`, `Survival`, `Custom`, etc.
- `GAME_SETTINGS_<KEY>`: maps snake case keys into `gameSettings` camelCase booleans, numbers, or strings (for example `GAME_SETTINGS_PLAYER_HEALTH_FACTOR=1.5`). Keys ending in `_MINUTES` automatically convert to Enshrouded nanoseconds (`dayTimeDuration`, `nightTimeDuration`, `fromHungerToStarving`).

## Modpacks and opt-in Kilnwarden

### Crucible or `.kilnpack` modpacks

Set `KILN_MODPACK_URL` to a `.kilnpack` HTTPS URL, a mounted file path under `/data`, or a Crucible pack code/link (`23AB-CDEF`, `kiln://crucible/...`, or `https://frostdev.io/kiln/crucible/...`). Set `KILN_MODPACK_SYNC=on_start` (apply when changed, default), `always` (re-apply every start), or `off`. Optional mod switches use `KILN_MODPACK_OPTIONAL="mod_a=on,mod_b=off"`.

### Opt-in Kilnwarden web panel

`KILNWARDEN_ENABLED` defaults to `false`. When set to `true`:

1. Downloads and installs the latest (or `KILNWARDEN_VERSION`) server release of `frostdev-ops/kilnwarden`.
2. Writes `kiln/data/kilnwarden/settings.json` using `KILNWARDEN_PORT` (default `8080`) and `KILNWARDEN_BIND` (default `0.0.0.0`), plus the TLS and reverse proxy variables below.
3. Provisions the initial `owner` account (`KILNWARDEN_USERNAME`, default `admin`) in `accounts.json` using PBKDF2-SHA256 (`600000` iterations). If `KILNWARDEN_PASSWORD` is not set, a secure random password is generated once and written with `0600` permissions to `/data/state/kilnwarden-password.txt`.

> Expose `8080/tcp` only over `127.0.0.1` (the Compose default), a VPN/WireGuard network, or a TLS reverse proxy when `KILNWARDEN_ENABLED=true`.

**Settings on each start.** The container writes the `KILNWARDEN_*` settings into `settings.json` every time it starts, so a changed variable takes effect after `docker compose up -d` (or a restart). A variable you leave unset does not touch the file: anything you changed by hand in `settings.json` or in the panel stays. When a variable is set, it wins over the file. The bundled `compose.yml` always sets `KILNWARDEN_PORT` (default `8080`) so the panel port matches the port mapping. `KILNWARDEN_ALLOWED_HOSTS` only adds names; it never removes one.

#### Putting Kilnwarden behind a reverse proxy

Kilnwarden enforces strict proxy and `Host` checks in `kiln/data/kilnwarden/settings.json`. In Docker, three environment variables map directly onto those settings:

- **`KILNWARDEN_REVERSE_PROXY`** (default `false`; writes `reverseProxy.enabled`):
  - Allows `KILNWARDEN_TLS_MODE=off` on a non-loopback `KILNWARDEN_BIND` (such as `0.0.0.0`, which Docker networking requires). Without `KILNWARDEN_REVERSE_PROXY=true`, `KILNWARDEN_TLS_MODE=off` on a non-loopback bind falls back to listening on `127.0.0.1` only inside the container.
  - Enables trusting `X-Forwarded-For`, `X-Forwarded-Proto`, and optional `X-Forwarded-Host` headers, **only** when the TCP peer IP matches `KILNWARDEN_TRUSTED_PROXIES`. When disabled or when the TCP peer is not trusted, `X-Forwarded-*` headers are ignored; plain HTTP connections from non-loopback peers are rejected with HTTP `403` (`plain HTTP requires a trusted reverse proxy`).
  - **Fail-closed header rules:** whenever a trusted proxy connects over plain HTTP from a non-loopback address or forwards any `X-Forwarded-*` header, it must send at most one header of each name (duplicate headers return HTTP `400` `ambiguous proxy headers`), one valid `X-Forwarded-For` IP list (comma-separated IPv4/IPv6 addresses, no `%` zone IDs, max 32 addresses and 1024 chars), and `X-Forwarded-Proto: https` (plain `http` or missing headers return HTTP `400`; on a WebSocket upgrade Kilnwarden 0.3.3 and later also take `wss` as `https`, and refuse `ws` like `http`). Kilnwarden walks `X-Forwarded-For` right-to-left and takes the rightmost address not listed in `KILNWARDEN_TRUSTED_PROXIES` as the real client IP (used for rate limits, audit logs, and `ipAllowlist`). `X-Forwarded-Host` is optional; if omitted, Kilnwarden uses the forwarded `Host` header.
  - On hosted-access relay streams (`*.kiln.nexus`), Kilnwarden never trusts `X-Forwarded-*` headers even from a listed proxy IP.
- **`KILNWARDEN_TRUSTED_PROXIES`** (default `127.0.0.1,::1`; writes `reverseProxy.trustedProxies`):
  - **Comma-separated** list (`,`, whitespace trimmed; not semicolon-separated). Applied by the container **only when `KILNWARDEN_REVERSE_PROXY` is set** (non-empty), and **replaces** the full `reverseProxy.trustedProxies` list in `settings.json` (include `127.0.0.1,::1` if you also want loopback trusted).
  - Supports **exact IPv4** (`172.20.0.2`), **exact IPv6** (`::1`, `fd00::1`), and **IPv4 or IPv6 CIDR ranges** (`172.20.0.0/24`, `172.18.0.0/16`, `10.0.0.0/8`, `192.168.1.0/24`, `fd00::/8`). IPv4-mapped IPv6 peers match their IPv4 ranges.
  - Does **not** accept hostnames (such as `caddy` or `nginx`), ports, or IPv6 zone IDs (`%eth0`). Any invalid entry causes Kilnwarden to reject the whole `settings.json` (`'<value>' is not an address or CIDR range` in `kiln.log`) and fall back to its last good config or loopback defaults.
  - **Docker networking note:** requests from another container on a Docker bridge network (or from a reverse proxy on the host reaching a published port) arrive from a Docker bridge IP (such as `172.18.0.x` or `172.17.0.1`), not `127.0.0.1`. Leaving `KILNWARDEN_TRUSTED_PROXIES` at `127.0.0.1,::1` with `KILNWARDEN_TLS_MODE=off` returns HTTP `403`. Keep the range narrow (your proxy's static IP or dedicated Docker bridge subnet rather than `0.0.0.0/0`), because trusted proxies are allowed to assert `X-Forwarded-For` and `X-Forwarded-Proto`.
- **`KILNWARDEN_ALLOWED_HOSTS`** (unset / empty by default; merged into `allowedHosts`):
  - Enforces Kilnwarden's DNS-rebinding `Host` check on both loopback and public binds. `localhost` and IPv4/IPv6 literals (with or without `:port`) are always allowed, plus any names in `settings.json` `tls.hostnames`. Every other DNS hostname not listed returns HTTP `421` (`unknown_host`: `this panel does not answer to that host name (settings: allowedHosts)`).
  - **Comma-separated** list (`,`, whitespace trimmed, lowercased; not semicolon-separated). Merged additively into `settings.json` `allowedHosts` without duplicates (to remove an old hostname later, edit `/data/server/kiln/data/kilnwarden/settings.json`).
  - Accepts **bare DNS hostnames only** (exact case-insensitive match): **no** `https://` scheme, **no** `:port`, **no** path, and **no** wildcards (`*.example.com` is not supported). Kilnwarden strips `:port` from the incoming `Host` or `X-Forwarded-Host` header before lookup, so `panel.example.com` matches `panel.example.com`, `panel.example.com:443`, and `panel.example.com:8443`, while putting `panel.example.com:8443` in `KILNWARDEN_ALLOWED_HOSTS` will fail with HTTP `421`.

**Origin, WebSocket, and HTTP/1.1 requirements:** Kilnwarden validates that every state-changing request (`POST`, `PUT`, `PATCH`, `DELETE`) and every WebSocket upgrade (`/api/core/ws`) sends a browser `Origin` matching `https://<resolved-host>` (including `:port` on non-443 ports). Use HTTP/1.1 upstream, pass WebSocket `Upgrade` and `Connection` headers, and preserve the browser's `Host` (including non-standard ports) or send `X-Forwarded-Host`. Kilnwarden also rejects chunked request bodies (`Transfer-Encoding: chunked`, HTTP `501`); standard buffered reverse-proxy defaults work cleanly.

##### Example `.env` behind a Docker reverse proxy

When the reverse proxy runs on a shared Docker network (for example, a dedicated `proxy` bridge with subnet `172.20.0.0/24`), you can omit publishing `8080/tcp` on the host entirely and set:

```dotenv
KILNWARDEN_ENABLED=true
KILNWARDEN_PORT=8080
KILNWARDEN_BIND=0.0.0.0
KILNWARDEN_TLS_MODE=off
KILNWARDEN_REVERSE_PROXY=true
KILNWARDEN_TRUSTED_PROXIES=127.0.0.1,::1,172.20.0.0/24
KILNWARDEN_ALLOWED_HOSTS=panel.example.com
```

The proxy examples below reach Kilnwarden by its container name (`kiln-enshrouded`), so the proxy and this container must share a Docker network. For example, with a proxy network you created once (`docker network create --subnet 172.20.0.0/24 proxy`), add to `compose.yml`:

```yaml
services:
  enshrouded:
    networks: [default, proxy]
networks:
  proxy:
    external: true
```

##### Caddy (`Caddyfile`)

Caddy automatically sends `X-Forwarded-For`, `X-Forwarded-Proto: https`, `X-Forwarded-Host`, preserves `Host`, and upgrades WebSockets over HTTP/1.1:

```text
panel.example.com {
    reverse_proxy kiln-enshrouded:8080
}
```

##### Nginx

Use HTTP/1.1, forward WebSocket headers, pass `$http_host` (so non-443 ports preserve `Origin`), and send `X-Forwarded-For` and `X-Forwarded-Proto: https`:

```nginx
map $http_upgrade $connection_upgrade {
    default upgrade;
    ''      close;
}

server {
    listen 443 ssl;
    server_name panel.example.com;

    # ssl_certificate / ssl_certificate_key ...

    location / {
        proxy_pass http://kiln-enshrouded:8080;
        proxy_http_version 1.1;
        proxy_set_header Host $http_host;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto $scheme;
        proxy_set_header Upgrade $http_upgrade;
        proxy_set_header Connection $connection_upgrade;
    }
}
```

If Nginx is directly internet-facing with no trusted proxy in front of it, you can also use `$remote_addr` instead of `$proxy_add_x_forwarded_for` so malformed client-supplied `X-Forwarded-For` headers never trigger HTTP `400`.

##### Traefik (Docker Compose labels)

With Traefik on the same Docker network terminating TLS on `websecure` (port 443), Traefik automatically sets `X-Forwarded-For`, `X-Forwarded-Proto`, `X-Forwarded-Host`, and WebSocket headers. On WebSocket upgrades (the live console) it sends `X-Forwarded-Proto: wss`, which Kilnwarden 0.3.3 and later accept as is:

```yaml
services:
  enshrouded:
    # ...
    labels:
      - "traefik.enable=true"
      - "traefik.http.routers.kilnwarden.rule=Host(`panel.example.com`)"
      - "traefik.http.routers.kilnwarden.entrypoints=websecure"
      - "traefik.http.routers.kilnwarden.tls=true"
      - "traefik.http.services.kilnwarden.loadbalancer.server.port=8080"
```

With Kilnwarden 0.3.2 or older the live console fails with HTTP `400` `invalid proxy scheme`; update Kilnwarden or add a middleware that forces `https`:

```yaml
      - "traefik.http.routers.kilnwarden.middlewares=kilnwarden-proto"
      - "traefik.http.middlewares.kilnwarden-proto.headers.customrequestheaders.X-Forwarded-Proto=https"
```

## Control port (manage the server from the Kiln Launcher)

The control port lets the Kiln Launcher on another PC manage this server: start, stop, restart, updates, backups, mods, config files, logs and the in-game admin pages, over one TLS port. It needs no SSH and no Docker socket. It is off until you turn it on, and needs Kiln 0.2.0-dev.33.3 or later in the container. The design and its security are in [`launcher/control-port.md`](launcher/control-port.md).

### Turning it on

1. In `.env`, set `KILN_CONTROL=on`. Also set `KILN_CONTROL_PUBLISH=0.0.0.0` to reach it from another PC. The default, `127.0.0.1`, publishes it for this machine only (or an SSH tunnel).
2. Run `docker compose up -d`.
3. Read the port, the certificate pin and the password with `docker logs kiln-enshrouded`:
   ```text
   ==================== Kiln control port ====================
   TCP 0.0.0.0:15637 in the container; compose publishes it on KILN_CONTROL_PUBLISH (127.0.0.1 unless set)
   Certificate pin: sha256//q1Hc...(example)...=
   Login 'owner', password: abcd-efgh-jkmn-pqrs-tuvw-xyz2
   (shown once; also in /data/state/control-password.txt, readable by the server's account only)
   Link it in the Kiln Launcher: Servers > Link a remote Kiln server
   ============================================================
   ```
4. Open TCP `15637` in the host's firewall, ideally only to the addresses (or the VPN) that use it.
5. In the Kiln Launcher: **Servers > Link a remote Kiln server**, with `your-host:15637`, the password, and the pin if you want to compare it.

Details:
- **Port.** The control port is TCP, on the query port's number (the game uses UDP on it), so one firewall rule by number covers both. `KILN_CONTROL_PORT` sets another; the compose file publishes whichever it is.
- **Password.** The generated one (24 characters) appears once in the container's output. It is never written to `/data/state/logs/manager.log`, and it stays in `/data/state/control-password.txt` (`docker exec kiln-enshrouded cat /data/state/control-password.txt`) until the owner changes the password from the launcher. To set your own, use `KILN_CONTROL_PASSWORD` (12 characters or more), or `KILN_CONTROL_PASSWORD_FILE` for a Docker secret. The environment wins at every start, so it is also how you get back in after losing a changed password.
- **Certificate.** The server makes its own certificate once and keeps it in `/data/state/control/`, so the pin stays the same across restarts and updates. To use your own PEM files, set `KILN_CONTROL_TLS_CERT` and `KILN_CONTROL_TLS_KEY`.
- **State** lives in `/data/state/control/` (logins, certificate, audit log, uploads), outside `/data/server`, so backups and support reports never carry it.
- **Older Kiln.** If the container's `kilnctl` has no control port (before 0.2.0-dev.33.3), the log says so once, and the port stays closed until an update brings one.
- **Kiln's in-game admin port.** With the control port on, Kiln.Admin's loopback port (KAP/1) leaves the query port's number to the control port and moves to query port + 1000.

### Start, stop and the hold

- A **Stop** from the launcher or `kiln-cmd stop` keeps the server stopped (held) until a **Start** from the launcher or `kiln-cmd start`, even across a container restart. **Restart** also clears the hold. The hold is the file `/data/state/held.json`.
- While held, the container keeps running and stays healthy, so `restart: unless-stopped` and orchestrators do not undo the Stop. The control port keeps answering.
- `kiln-cmd state` prints what the launcher sees: `running`, `stopped`, `held`, `starting`, `stopping` or `updating`, with the update's stage. The same is in `/data/state/manager-state.json`.
- A **restore** from the launcher first takes a safety backup (`pre-restore`), then stops the server, restores, and starts it again unless it is held.

### Mods and config files from the launcher

The image copies `/data/mods` and `/data/config` into the server at every start, so a launcher change to one of their files is made in `/data/mods` or `/data/config` itself, and the next start keeps it. Each mod has an origin:

| Origin | Where it comes from | What the launcher can do |
|---|---|---|
| `folder` | `/data/mods` | Remove (the file moves to `/data/mods/.kiln-removed/<time>/`), switch off (to `/data/mods/.kiln-disabled/`), switch on, put back, replace |
| `server` | placed straight into the server (for example by the launcher) | Everything, in the server folder |
| `modpack` | `KILN_MODPACK_URL` | Nothing: change the modpack |
| `kilnwarden` | the image's Kilnwarden (`KILNWARDEN_*`) | Nothing |
| `kiln` | Kiln's own files | Nothing |

- **Read-only folders.** Mount `/data/mods` or `/data/config` read-only (`:ro`) to keep their contents to yourself. The launcher then shows them as locked (`host-folder-read-only`), and changes to them are refused.
- **Uploads.** An uploaded mod is written into `/data/mods`. A file with the same name, or another file that installs the same mod (also a switched-off one), moves to `.kiln-removed` first. A mod placed straight into the server (origin `server`) is replaced in the server folder instead.
- **Switching on and putting back** are refused while something else now installs the same mod: the modpack, Kilnwarden, Kiln, another file in `/data/mods`, or a copy placed straight into the server. Remove that one first.
- **When it applies.** A change takes effect at the next start of the server. If the container stops between moving a file and copying the result into the server, the next start finishes the job. Kiln never empties `.kiln-removed`; delete old entries yourself.
- **Changes made by hand.** When the launcher opens (or refreshes) the server's mod list, the image first syncs `/data/mods` if anything in it changed since the last sync, so a mod you dropped in or deleted shows without a restart. It still takes effect at the next start of the server, as every change here does. It compares names, sizes and times only; nothing is copied when nothing changed. A busy server (an update, a backup, a start) is not asked, and the list shows the server folder as it is.
- **Config files.** Editing a file that comes from `/data/config` writes both `/data/config` and the server's copy.
- **`enshrouded_server.json`.** In `merge` and `env` mode, settings that come from environment variables (`SERVER_NAME`, `QUERY_PORT`, `SERVER_SLOT_COUNT`, group passwords, `GAME_SETTINGS_*`, ...) win at every start. The launcher shows them as set by the host. In `file` mode, the launcher edits `/data/config/enshrouded_server.json`.

### Behind a TCP proxy (Traefik, HAProxy)

- A proxy that terminates TLS breaks the login (the login is tied to the TLS connection). Use TCP passthrough.
- A TCP proxy hides the clients' addresses, which the per-address login limits need, unless it sends the PROXY protocol. Turn the PROXY protocol on in the proxy. Then give the proxy a fixed address on its Docker network and name only that address in `KILN_CONTROL_PROXY_FROM`.
- Never name a Docker network's range (`172.18.0.0/16`) or its gateway (`172.18.0.1`). Docker brings outside clients in from the gateway's address, and they could then claim to be anyone. Hostnames are refused.
- Traefik, with TCP passthrough by name (SNI) on 443, so several servers can share it:
  ```yaml
  services:
    traefik:
      # ...
      networks:
        kiln:
          ipv4_address: 172.18.0.10
    enshrouded:
      # ...
      networks: [kiln]
      environment:
        KILN_CONTROL: "on"
        KILN_CONTROL_PROXY_FROM: 172.18.0.10
      labels:
        - "traefik.enable=true"
        - "traefik.tcp.routers.kiln-srv1.rule=HostSNI(`srv1.example.com`)"
        - "traefik.tcp.routers.kiln-srv1.entrypoints=websecure"
        - "traefik.tcp.routers.kiln-srv1.tls.passthrough=true"
        - "traefik.tcp.services.kiln-srv1.loadbalancer.server.port=15637"
        - "traefik.tcp.services.kiln-srv1.loadbalancer.proxyprotocol.version=2"
  networks:
    kiln:
      ipam:
        config:
          - subnet: 172.18.0.0/16
  ```
  The launcher then links `srv1.example.com:443`. Do not turn on `proxyProtocol.insecure` or wide `proxyProtocol.trustedIPs` on Traefik's public entrypoint. (Traefik itself has not been tried against the control port yet; HAProxy and nginx have.)
- HAProxy: `server srv1 enshrouded:15637 send-proxy-v2 check`. nginx `stream`: `proxy_protocol on;`.

### Host networking

On a bridge network (the default), each container has its own loopback, so nothing collides between servers. With `network_mode: host`, all servers share the host's ports. Kiln.Admin's fallback ports (query port + 1000, + 2000, ...) can then meet another server's control port. Prefer bridge networking. If you use host networking, keep the servers' query ports close together (`15637`, `15638`, ...), and set each server's `KILN_CONTROL_PORT` if you move it.

## Atomic backups and restore

Backups archive both `savegame/` (from `saveDirectory` in `enshrouded_server.json`) and `kiln/data/` together using `tar` + `zstd` (default) or `gzip`, accompanied by a `.manifest.json` recording `timestamp`, `reason`, `gameBuild`, `kilnVersion`, `archiveSha256`, and included roots.

- Scheduled interval: `BACKUP_CRON="0 */4 * * *"` (`BACKUP_ENABLED=true`).
- Lifecycle hooks: `BACKUP_ON_START=false`, `BACKUP_BEFORE_UPDATE=true`, `BACKUP_ON_STOP=true`.
- Retention: `BACKUP_KEEP=20` keeps the newest 20 managed archives and never touches unrelated files.

Manual commands from the host:

```bash
docker exec kiln-enshrouded kiln-backup
docker exec kiln-enshrouded kiln-backup list
docker stop kiln-enshrouded
docker compose run --rm --entrypoint /usr/local/bin/kiln-backup enshrouded --offline restore /data/backups/enshrouded-kiln-....tar.zst
```

## Migrating from `mornedhels/enshrouded-server`

If you already run `mornedhels/enshrouded-server` with an existing data volume:

1. Stop and back up your existing container and save folder.
2. Copy or move your server directory (`enshrouded_server.exe`, `savegame/`, `enshrouded_server.json`) into `./data/server/`, or place your custom `enshrouded_server.json` into `./data/config/enshrouded_server.json`.
3. Keep your existing `PUID`, `PGID`, `QUERY_PORT`, `SERVER_NAME`, `SERVER_SLOT_COUNT`, `SERVER_PASSWORD`, and `BACKUP_CRON` environment variables (Enshrouded uses a single UDP port via `QUERY_PORT`, default `15637`, so legacy `GAME_PORT` / `15636` is no longer needed or read). If you mount an existing `enshrouded_server.json`, `SERVER_CONFIG_MODE=merge` preserves all existing `gameSettings` and `userGroups`.
4. Start the container with `docker compose up -d`. Kiln automatically deploys onto the existing server directory without wiping `savegame/` or `enshrouded_server.json`.

## Server speed: `fsync` and `ntsync`

With players online, the server needs one of two fast paths from the host's kernel. Without either it is slow: 10 to 30 steps a second with one player in our tests, instead of up to 60.

- **fsync** (since 0.2.0-dev.33.34) needs nothing from you: Linux 5.16 or newer on the host, and Docker 20.10.18 or newer. An older Docker's security filter refuses the kernel call it uses (`futex_waitv`), and so may another runtime's or a hosting panel's. `WINEFSYNC=0` turns it off.
- **ntsync** needs Linux 6.14 or newer with the `ntsync` module loaded (`/dev/ntsync` exists on the host). Uncomment `devices: ["/dev/ntsync:/dev/ntsync"]` in `compose.yml`; the server then uses it instead of fsync.

The container's log says which one a start uses: `Wine uses fsync`, `Wine uses ntsync (/dev/ntsync)`, or a warning that the server will be slow, with the reason. The server starts either way.

## Day-to-day CLI helpers

All wrappers drop privileges to `PUID:PGID` cleanly when invoked via `docker exec`:

| Command | Action |
|---|---|
| `docker exec kiln-enshrouded kiln-cmd status` | Show `kilnctl status` for the running instance |
| `docker exec kiln-enshrouded kiln-cmd preflight` | Validate Wine prefix, server files, and Kiln deploy state |
| `docker exec kiln-enshrouded kiln-cmd restart` | Clean stop, config/mod sync, and restart |
| `docker exec kiln-enshrouded kiln-cmd stop` | Clean stop that stays stopped (held), also across a container restart |
| `docker exec kiln-enshrouded kiln-cmd start` | Clear the hold and start the server |
| `docker exec kiln-enshrouded kiln-cmd state` | Print the manager's state (`running`, `held`, `updating`, ...) |
| `docker exec kiln-enshrouded kiln-update` | Trigger a coordinated Kiln + SteamCMD update check |
| `docker exec kiln-enshrouded kiln-update --dry-run` | Print what an update check would do without modifying files |
| `docker exec kiln-enshrouded kiln-sync` | Re-sync `/data/mods`, `/data/config`, modpack, and Kilnwarden |
| `docker exec kiln-enshrouded kiln-backup` | Run an immediate atomic backup |
| `docker exec kiln-enshrouded kiln-healthcheck` | Run the container health check (`kilnctl status` + UDP `A2S_INFO`, and the control port when it is on; healthy while held) |

## Process supervision and external orchestrators

By default, the container's Python supervisor (`kiln_docker.manager`) restarts `kilnctl run` inside the container:

- **`AUTO_RESTART=true`** (default): unexpected non-zero exits (other than `1`, `2`, `3`, and `75`) restart in-container with exponential backoff (`5s`, `10s`, `20s`, `40s`, capped at `60s`) until `MAX_CRASH_RESTARTS` (default `10`; `0` means unlimited) is exceeded, at which point the container exits with that non-zero code.
- **`RESTART_ON_EXIT=true`** (default): clean exits with code `0` (a stop from inside the game or from Kilnwarden) re-sync and restart the server inside the container. `kiln-cmd stop` and a Stop from the launcher hold the server stopped instead (see "Start, stop and the hold").
- **Explicit admin restarts (exit `75`):** Kilnwarden restart requests always re-sync and restart cleanly inside the container without tearing it down.
- **Kiln startup policy refusals (exit `1`, `2`, or `3`):** always halt and exit the container immediately with that exit code so you can fix the mod list instead of loop-restarting.

If you want an external orchestrator (Docker `restart: unless-stopped` or `on-failure`, Kubernetes, Pterodactyl, Nomad, or systemd) to own container restarts, crash counters, backoff, and alerts instead of the in-container supervisor, disable both in-container restart loops:

```dotenv
AUTO_RESTART=false
RESTART_ON_EXIT=false
```

With both set to `false`:

- A clean server exit (`0`) exits the container cleanly with status `0`.
- An unexpected crash exits the container immediately with its non-zero exit code so the orchestrator observes the failure directly.
- Admin restart requests (exit `75`) still re-sync and restart in-container, and Kiln policy refusals (`1`, `2`, `3`) still exit with that code.
- Note that `BACKUP_ON_STOP=true` runs on container `SIGTERM`/`SIGINT` (`docker stop`), not when the server process exits on its own under `AUTO_RESTART=false` or `RESTART_ON_EXIT=false`.

### HashiCorp Nomad (community example)

For multi-instance hosts already running HashiCorp Nomad, [sneh0nja](https://github.com/sneh0nja) contributed a parameterized Nomad job template and host-volume definition (community example; not exercised in Kiln's automated test suite):

- Job template: [`docker/server/examples/nomad/enshrouded.template.hcl`](../../docker/server/examples/nomad/enshrouded.template.hcl)
- Host volume example: [`docker/server/examples/nomad/enshrouded.example.volume.hcl`](../../docker/server/examples/nomad/enshrouded.example.volume.hcl)

What the template configures:

- **Container & supervision:** runs `registry.frostdev.io/kiln/server:latest` with the Docker (or Podman) driver, `AUTO_RESTART=false` + `RESTART_ON_EXIT=false`, `STOP_TIMEOUT=90`, and `kill_timeout = "120s"` so graceful stop and `BACKUP_ON_STOP=true` finish cleanly.
- **Networking & ports:** bridge networking (`mode = "bridge"`) with a static UDP game port (`QUERY_PORT`) and optional Kiln control port (`KILN_CONTROL=on`), plus Traefik ingress tags for the Kilnwarden panel.
- **Optional Consul Connect & HashiCorp Vault:** Kilnwarden binds to `127.0.0.1` inside the container and is routed through a Consul Connect sidecar, while `PASSWORD_ADMIN` and `PASSWORD_PLAYER` are templated from Vault (`kv/data/nomad/<namespace>/enshrouded.<id>`). Both integrations are clearly commented in the HCL so you can remove them if you do not run Consul or Vault.

To launch an instance:

1. Register a host volume per server (Nomad host volumes cannot be templated inside the job):
   ```bash
   # Static host directory:
   nomad volume register docker/server/examples/nomad/enshrouded.example.volume.hcl
   # Or with the Nomad mkdir host-volume plugin:
   nomad volume create docker/server/examples/nomad/enshrouded.example.volume.hcl
   ```
2. Run the parameterized job:
   ```bash
   nomad run \
     -var='id=example' \
     -var='name=Example Server' \
     -var='port=16637' \
     -var='admin_domain=panel.example.com' \
     docker/server/examples/nomad/enshrouded.template.hcl
   ```
3. If using Consul Connect with intentions enabled, allow Traefik to reach the Kilnwarden service:
   ```bash
   consul intention create traefik enshrouded-example-admin
   ```

Adapting and caveats:

- **Without Vault:** remove the `vault {}` block and the `{{ with secret ... }}` / `{{ end }}` wrapper in the `template` block, and pass passwords through your own secret store or Nomad variables.
- **Without Consul Connect:** remove the `connect {}` block and the `traefik.consulcatalog.connect=true` tag, expose port `8080` in the `network` block, change `KILNWARDEN_BIND=0.0.0.0`, and set `KILNWARDEN_TRUSTED_PROXIES` to your reverse proxy's IP/CIDR.
- **Health checks and restart rules:** the example omits Nomad `check` and `restart` stanzas (currently relying on the container's own health check and Nomad's default restarts); add explicit Nomad `restart` / `reschedule` policies and a `kiln-healthcheck` check for production clusters.
- **Storage:** local host volumes are recommended over network volumes due to savegame I/O latency.

## Multi-server scaling

Run multiple independent modded servers on the same host by copying the Compose folder (or defining multiple services) with separate `/data` directories and distinct host ports (`15637`, `15638` UDP for `QUERY_PORT`, the same numbers on TCP for the control port, and `8080`, `8081` TCP for Kilnwarden). You can also split `/data/mods` or `/data/backups` per service while sharing the same `registry.frostdev.io/kiln/server` image.

## All environment variables

| Variable | Default | Purpose |
|---|---|---|
| `PUID`, `PGID`, `TZ` | `1000`, `1000`, `UTC` | Non-root UID/GID inside container (any non-zero ID, also one an account in the image already has) and timezone |
| `DATA_DIR` | `/data` | Base mount path (`SERVER_DIR`, `MODS_DIR`, `CONFIG_DIR`, `BACKUP_DIR`, `PREFIX_DIR`, `STATE_DIR`) |
| `KILN_INSTANCE_NAME` | `enshrouded` | `kilnctl` instance name |
| `KILN_CHANNEL`, `KILN_VERSION` | `dev`, `latest` | Kiln release channel (`dev`/`beta`) and pinned version or `latest` |
| `UPDATE_ON_START` | `true` | Run coordinated update check before starting the server (`false`: no update at the start; a partly installed Kiln is still installed again at its own version, step 1) |
| `KILN_HOLD_UNSUPPORTED_GAME_UPDATE` | `true` | Hold Steam game updates until Kiln publishes verified build support |
| `ALLOW_UNVERIFIED_GAME_BUILD` | `false` | Allow Steam update/start even without a verified Kiln build record |
| `UPDATE_CRON`, `UPDATE_CHECK_INTERVAL_MIN` | empty, `0` | Background UTC cron or polling interval for coordinated updates |
| `KILN_POLICY`, `KILN_SAMPLES`, `KILN_ENABLE` | `ask` (`any` if unverified allowed), `false`, `true` | `kilnctl` build policy, sample mod deployment, and Kiln enable switch |
| `WINEFSYNC` | `1` | `0` runs Wine without fsync ([server speed](#server-speed-fsync-and-ntsync)) |
| `REQUIRE_NTSYNC` | `auto` | Read only by a `kilnctl` older than 0.2.0-dev.33.34 (a pinned `KILN_VERSION`): `true` refuses a start without `/dev/ntsync` |
| `WINEDEBUG`, `STOP_TIMEOUT` | `-all`, `90` | Wine debug flags and graceful stop timeout in seconds. A game that hangs after its save is complete on disk is ended earlier, and the log then says "the world is saved" ([A stop that hangs](kilnctl.md#a-stop-that-hangs), since 0.2.0-dev.33.35) |
| `SERVER_CONFIG_MODE` | `merge` | `merge`, `env`, or `file` |
| `SERVER_NAME`, `SERVER_IP`, `SERVER_SLOT_COUNT`, `QUERY_PORT` | `Kiln Enshrouded Server`, `0.0.0.0`, `16`, `15637` | Core server metadata, bind IP, slots (`MAX_PLAYERS`/`SERVER_SLOTS` aliases), and single UDP game/query port |
| `SERVER_PASSWORD`, `USER_GROUPS`, `GAME_SETTINGS_*` | unset | Password (`Friend` group), custom JSON `userGroups`, and game rule overrides |
| `KILN_MODPACK_URL`, `KILN_MODPACK_SYNC` | unset, `on_start` | Crucible / `.kilnpack` URL or path and sync mode (`on_start`, `always`, `off`) |
| `KILN_MODPACK_OPTIONAL`, `KILN_MODPACK_APPLY_SETTINGS`, `KILN_MODPACK_ALLOW_HTTP` | unset, `true`, `false` | Optional mod switches, pack settings toggle, and plaintext HTTP opt-in |
| `KILNWARDEN_ENABLED`, `KILNWARDEN_VERSION`, `KILNWARDEN_EDITION` | `false`, `latest`, `github` | Enable/pin Kilnwarden web admin mod (`github` or `nexus`) |
| `KILNWARDEN_PORT`, `KILNWARDEN_BIND`, `KILNWARDEN_BIND_HOST`, `KILNWARDEN_USERNAME`, `KILNWARDEN_PASSWORD` | `8080`, `0.0.0.0`, `127.0.0.1`, `admin`, auto | Kilnwarden listener, Compose host bind IP, and owner account credentials (`KILNWARDEN_ADMIN_USER` alias) |
| `KILNWARDEN_TLS_MODE`, `KILNWARDEN_TLS_CERT`, `KILNWARDEN_TLS_KEY` | `self-signed`, unset, unset | Kilnwarden TLS mode (`self-signed`, `file`, `off`, `acme`) and PEM paths for `file` mode |
| `KILNWARDEN_REVERSE_PROXY`, `KILNWARDEN_TRUSTED_PROXIES`, `KILNWARDEN_ALLOWED_HOSTS` | `false`, `127.0.0.1,::1`, unset | Reverse-proxy mode, comma-separated trusted proxy IPs/CIDRs (applied when `KILNWARDEN_REVERSE_PROXY` is set), and comma-separated bare DNS hostnames |
| `BACKUP_ENABLED`, `BACKUP_CRON`, `BACKUP_COMPRESSION`, `BACKUP_KEEP` | `true`, `0 */4 * * *`, `zstd`, `20` | Scheduled backups of `savegame/` + `kiln/data/`, compression (`zstd`/`gzip`), retention count |
| `BACKUP_ON_START`, `BACKUP_BEFORE_UPDATE`, `BACKUP_ON_STOP` | `false`, `true`, `true` | Lifecycle backup triggers |
| `HEALTHCHECK_QUERY`, `HEALTHCHECK_TIMEOUT`, `HEALTHCHECK_QUERY_HOST`, `PREFLIGHT_ON_START` | `true`, `3`, unset, `true` | Toggle UDP `A2S_INFO` health query and startup `kilnctl preflight` |
| `AUTO_RESTART`, `RESTART_ON_EXIT`, `MAX_CRASH_RESTARTS` | `true`, `true`, `10` | In-container restart policy; set `AUTO_RESTART=false` and `RESTART_ON_EXIT=false` for external orchestrators |
| `KILN_CONTROL`, `KILN_CONTROL_PUBLISH` | `off`, `127.0.0.1` | The control port, and where compose publishes it on the host (see "Control port") |
| `KILN_CONTROL_PORT`, `KILN_CONTROL_BIND` | the query port, `0.0.0.0` | Its TCP port and address in the container (`::` for dual stack) |
| `KILN_CONTROL_PASSWORD`, `KILN_CONTROL_PASSWORD_FILE` | unset (generated once) | The `owner` login's password (12+ characters), or a file holding it (Docker secrets) |
| `KILN_CONTROL_TLS_CERT`, `KILN_CONTROL_TLS_KEY` | unset | Your own certificate and key (PEM) instead of the generated one |
| `KILN_CONTROL_PROXY_FROM` | unset | Only with a TCP proxy in front that sends the PROXY protocol: that proxy's own address (comma-separated addresses; never a network range or gateway, no hostnames) |

## Building from source or release artifacts

```bash
# Build using the latest Frostdev dev release artifacts
./docker/server/build.sh --channel dev

# Build directly from a staged release directory or Cargo workspace build
./docker/server/build.sh --release-dir /path/to/release
./docker/server/build.sh --from-source --bundle /path/to/kiln-runtime-*.zip

# Push to registry.frostdev.io (16 MiB chunked uploads via scripts/oci_push.py;
# auto-loads ~/.config/kiln-release/registry.env when env vars are unset)
./docker/server/push.sh --release-dir /path/to/release --channel dev
```

## See also

- [Dedicated Servers](dedicated-servers.md)
- [Your own Linux server](linux-server.md)
- [kilnctl CLI reference](kilnctl.md)
- [Build Packs](build-packs.md)
