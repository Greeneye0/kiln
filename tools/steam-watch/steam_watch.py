#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""steam_watch.py: watch Steam for new Enshrouded builds and fetch a new dedicated server at once.

One run = one poll (a systemd --user timer runs it every 2.5 minutes, see systemd/):

  1. Asks Steam, anonymously, for the public branch build ids of the dedicated server (app 2278520) and the game
     client (app 1203620): `steamcmd +login anonymous +app_info_update 1 +app_info_print ...` with a private HOME
     (default /mnt/Dongus/kiln-wave/sfi/out/steamhome). It never reads or writes the owner's Steam folders.
  2. A build id that changed is an alert: one line in the append-only inbox file (default
     /mnt/Dongus/kiln-wave/inbox/game-builds.log, tab separated: time, event, side, build, text) and a KilnBot post in
     #claude, without pings. Paths in alert texts are relative to --root (default /mnt/Dongus/kiln-wave).
  3. A server build that is not in sfi/out/binaries/server-<build> yet is downloaded anonymously into
     sfi/out/steam/server-<build> (through server-<build>.partial), and its exe (and steam_api64.dll) is copied
     read-only into sfi/out/binaries/server-<build> with a SOURCE.txt. Static analysis only: nothing here runs it.
     The client is never downloaded: its exe comes from the owner's PC copy.
  4. A program that lies in the state dir under the name after-fetch gets every server build that is fetched from then
     on, once: after-fetch BUILD INSTALL-FOLDER. Bringing the build to where labs run is its work (`pipe lab game new`,
     labs/README.md). It runs in a systemd unit of its own (kiln-after-fetch-<build>), so the polls go on meanwhile, and a
     later one puts its last line and whether it ended with 0 into an alert. What it says goes to after-<build>.log.
     It is not tried again by itself, and it is ended after 45 minutes. No such program: nothing more happens.

Fail closed: output it cannot read changes nothing (no alert, no fetch); after 3 unreadable polls in a row it says so
once. Idempotent and safe to restart: the state (state.json in the state dir) is written atomically, a fetch resumes
its .partial folder, completed binaries are published atomically, inbox alerts are journaled before append. Discord
retries reuse a nonce (deduplicated within Discord's limited window, not an exactly-once guarantee). Bounded: watch.log rotates
(one old copy), the last 5 fetch logs are kept, 3 fetch tries per build, 24 post tries per alert, 50 queued posts.
The KilnBot token is read at run time from ~/.config/kilnbot/kilnbot.env (KILNBOT_TOKEN); it is never logged.

  steam_watch.py [poll] [--dry-run] [--fixture FILE] [--discord on|dry|off] [--retry-fetch] [--save-raw FILE] ...
  steam_watch.py status
  steam_watch.py install         copy this script and the unit files into place (does not enable them)

--dry-run asks Steam with a temporary private HOME and prints what it would do; it writes no state, inbox, post or
server download, and ignores --save-raw. --fixture FILE reads
recorded app_info_print output instead of asking Steam, never downloads and never posts (Discord dry: the payloads go
to discord-dry.jsonl in the state dir).
"""
from __future__ import annotations

import argparse
import fcntl
import hashlib
import json
import os
import pwd
import re
import shutil
import signal
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request
from dataclasses import dataclass, field, replace
from datetime import datetime, timezone
from pathlib import Path
from typing import Callable
from zoneinfo import ZoneInfo

GIB = 1 << 30
TZ = ZoneInfo("America/New_York")  # the owner's local time
DEFAULT_ROOT = Path("/mnt/Dongus/kiln-wave")
CHANNEL = "1572484408068542494"  # #claude
DISCORD_API = "https://discord.com/api/v10"
SUCCESS = "Success! App '{}'"


@dataclass(frozen=True)
class App:
    side: str
    id: str
    name: str
    exe: str


SERVER = App("server", "2278520", "Enshrouded dedicated server", "enshrouded_server.exe")
CLIENT = App("client", "1203620", "Enshrouded game client", "enshrouded.exe")
APPS = (SERVER, CLIENT)
EXTRA_FILES = ("steam_api64.dll",)  # copied next to the server exe when present (as the hand-made copies have it)


class ConfigError(Exception):
    pass


class QueryError(Exception):
    pass


class FetchError(Exception):
    pass


# ---------------------------------------------------------------------------------------------------------------
# configuration

def _owner_home() -> Path:
    try:
        return Path(pwd.getpwuid(os.getuid()).pw_dir)
    except KeyError:
        return Path.home()


def _inside(p: Path, base: Path) -> bool:
    try:
        p.relative_to(base)
        return True
    except ValueError:
        return False


def _resolve_allowed(path: Path, forbidden: set[Path]) -> Path:
    """Resolve links component by component, rejecting a forbidden target BEFORE probing it."""
    if not path.is_absolute():
        raise ConfigError(f"use an absolute path: {path}")
    pending, current, links = list(path.parts[1:]), Path("/"), 0
    while pending:
        part = pending.pop(0)
        if part == "..":
            current = current.parent
            continue
        current /= part
        if any(_inside(current, f) for f in forbidden):
            raise ConfigError(f"refusing protected Steam/wave path: {path}")
        if current.is_symlink():
            links += 1
            if links > 40:
                raise ConfigError(f"too many symlinks in {path}")
            target = Path(os.readlink(current))
            current = Path("/") if target.is_absolute() else current.parent
            pending = list(target.parts[1:] if target.is_absolute() else target.parts) + pending
    return current


def _forbidden_paths() -> set[Path]:
    homes = {_owner_home(), Path.home()}
    homes |= {_resolve_allowed(h, set()) for h in homes}
    return {h / suffix for h in homes for suffix in
            (".local/share/Steam", ".steam", ".var/app/com.valvesoftware.Steam")} | {Path("/mnt/Dongus/kiln-wave/dev28")}


def valid_buildid(value) -> bool:
    return isinstance(value, str) and re.fullmatch(r"[0-9]{1,19}", value) is not None


def ascii_number(value, max_digits: int) -> bool:
    return isinstance(value, str) and 0 < len(value) <= max_digits and value.isascii() and value.isdigit()


@dataclass
class Config:
    root: Path
    steam_home: Path
    steam_dir: Path
    binaries: Path
    state_dir: Path
    inbox: Path
    steamcmd: str = "steamcmd"
    branch: str = "public"
    discord: str = "on"  # on | dry | off
    channel: str = CHANNEL
    token_file: Path = field(default_factory=lambda: _owner_home() / ".config/kilnbot/kilnbot.env")
    poll_timeout: int = 180
    fetch_timeout: int = 3 * 3600
    after_timeout: int = 45 * 60
    after_unit: tuple = ("systemd-run", "--user", "--collect", "--quiet")
    max_fetch_attempts: int = 3
    fail_alert_after: int = 3
    max_post_attempts: int = 24
    max_outbox: int = 50
    log_max_bytes: int = 512 * 1024
    keep_fetch_logs: int = 5
    keep_fetch_states: int = 20
    reserve_bytes: int = 5 * GIB
    default_install_bytes: int = int(8.5 * GIB)
    drop_appinfo_cache: bool = True

    @classmethod
    def for_root(cls, root: Path) -> "Config":
        out = root / "sfi" / "out"
        return cls(root=root, steam_home=out / "steamhome", steam_dir=out / "steam", binaries=out / "binaries",
                   state_dir=out / "steam-watch", inbox=root / "inbox" / "game-builds.log")

    @property
    def state_file(self) -> Path:
        return self.state_dir / "state.json"

    @property
    def log_file(self) -> Path:
        return self.state_dir / "watch.log"

    @property
    def lock_file(self) -> Path:
        return self.state_dir / "lock"

    @property
    def after_fetch(self) -> Path:
        return self.state_dir / "after-fetch"

    @property
    def discord_dry_file(self) -> Path:
        return self.state_dir / "discord-dry.jsonl"

    @property
    def last_raw_file(self) -> Path:
        return self.state_dir / "last-appinfo.txt"

    def checked_path(self, path: Path) -> Path:
        return _resolve_allowed(path, _forbidden_paths())

    def check(self) -> None:
        """Validate every input/output path without reading the protected Steam trees, even through links."""
        if self.discord not in ("on", "dry", "off"):
            raise ConfigError(f"--discord must be on, dry or off, not {self.discord!r}")
        if not re.fullmatch(r"[A-Za-z0-9_.-]+", self.branch):
            raise ConfigError(f"bad branch name {self.branch!r}")
        forbidden = _forbidden_paths()
        for p in (self.steam_home, self.steam_dir, self.binaries, self.state_dir, self.inbox, self.token_file):
            _resolve_allowed(p, forbidden)
        home = _resolve_allowed(self.steam_home, forbidden)
        if home in {_resolve_allowed(h, forbidden) for h in (_owner_home(), Path.home())}:
            raise ConfigError("the Steam HOME must be a private folder, not your home")
        # SteamCMD follows .steam/root, .steam/steam and its cache links. A private top-level HOME alone is not enough.
        for root in (home, self.steam_dir, self.binaries, self.state_dir):
            for base, dirs, files in os.walk(root):
                for name in dirs + files:
                    p = Path(base) / name
                    if p.is_symlink():
                        target = _resolve_allowed(p, forbidden)
                        if root == home and not _inside(target, home):
                            raise ConfigError(f"private Steam HOME symlink escapes it: {p}")


# ---------------------------------------------------------------------------------------------------------------
# steamcmd output

ANSI = re.compile(r"\x1b\[[0-9;?]*[ -/]*[@-~]")
APP_HEADER = re.compile(r'^[ \t]*"(\d+)"[ \t]*$', re.M)


def strip_ansi(s: str) -> str:
    return ANSI.sub("", s).replace("\r", "")


def _tokens(text: str, pos: int):
    """VDF text tokens from pos: ('{'|'}'|'s', value, end)."""
    n = len(text)
    while pos < n:
        c = text[pos]
        if c.isspace():
            pos += 1
        elif text.startswith("//", pos):
            e = text.find("\n", pos)
            pos = n if e < 0 else e + 1
        elif c in "{}":
            yield c, c, pos + 1
            pos += 1
        elif c == '"':
            out, pos = [], pos + 1
            while True:
                if pos >= n:
                    raise ValueError("unterminated string")
                c = text[pos]
                if c == "\\" and pos + 1 < n:
                    out.append({"n": "\n", "t": "\t", "\\": "\\", '"': '"'}.get(text[pos + 1], text[pos + 1]))
                    pos += 2
                elif c == '"':
                    pos += 1
                    break
                else:
                    out.append(c)
                    pos += 1
            yield "s", "".join(out), pos
        else:
            m = re.compile(r'[^\s{}"]+').match(text, pos)
            tok, pos = m.group(0), m.end()
            if tok.startswith("[") and tok.endswith("]"):
                continue  # a VDF platform conditional such as [$WIN32]
            yield "s", tok, pos


def _parse_object(text: str, pos: int, max_depth: int = 64) -> tuple[str, dict, int]:
    """Parses `"key" { ... }` at pos; returns (key, object, end)."""
    toks = _tokens(text, pos)
    kind, key, _ = next(toks)
    if kind != "s":
        raise ValueError("expected a key")
    kind, _, _ = next(toks)
    if kind != "{":
        raise ValueError("expected {")
    root: dict = {}
    stack = [root]
    pending = None
    for kind, val, end in toks:
        if kind == "}":
            if pending is not None:
                raise ValueError(f"key {pending!r} has no value")
            stack.pop()
            if not stack:
                return key, root, end
        elif kind == "{":
            if pending is None:
                raise ValueError("object without a key")
            child: dict = {}
            stack[-1][pending] = child
            stack.append(child)
            pending = None
            if len(stack) > max_depth:
                raise ValueError("nested too deep")
        elif pending is None:
            pending = val
        else:
            stack[-1][pending] = val
            pending = None
    raise ValueError("unterminated object")


def _parse_blocks(text: str) -> tuple[dict[str, dict], dict[str, str]]:
    text = strip_ansi(text)
    apps: dict[str, dict] = {}
    errors: dict[str, str] = {}
    for m in APP_HEADER.finditer(text):
        appid = m.group(1)
        try:
            key, obj, _ = _parse_object(text, m.start())
        except (ValueError, StopIteration) as e:
            errors[appid] = f"app {appid}: unreadable app info ({e or 'truncated'})"
            continue
        apps[key] = obj
        errors.pop(key, None)
    return apps, errors


def parse_app_info(text: str) -> dict[str, dict]:
    """steamcmd app_info_print output -> {appid: app info}. Lines around the VDF blocks are ignored."""
    return _parse_blocks(text)[0]


@dataclass
class Build:
    buildid: str | None
    timeupdated: int | None
    error: str | None = None
    install_bytes: int | None = None  # the branch's depot manifests' size (the install size), when Steam gives it


def read_builds(text: str, branch: str = "public") -> dict[str, Build]:
    """{side: Build} for the server and the client; a side Steam's output does not answer has .error (fail closed)."""
    apps, errors = _parse_blocks(text)
    plain = strip_ansi(text)
    out = {}
    for app in APPS:
        info = apps.get(app.id)
        if info is None:
            why = errors.get(app.id)
            if not why:
                why = f"no app info for {app.id} in steamcmd's output"
                if f"No app info for AppID {app.id}" in plain:
                    why += " (steamcmd: no app info found)"
            out[app.side] = Build(None, None, why)
            continue
        depots = info.get("depots")
        branches = depots.get("branches") if isinstance(depots, dict) else None
        br = branches.get(branch) if isinstance(branches, dict) else None
        if not isinstance(br, dict):
            out[app.side] = Build(None, None, f"app {app.id} has no '{branch}' branch in its app info")
            continue
        bid = br.get("buildid")
        if not valid_buildid(bid):
            out[app.side] = Build(None, None, f"app {app.id} '{branch}': build id {bid!r} is not a number")
            continue
        tu = br.get("timeupdated")
        tu = int(tu) if ascii_number(tu, 14) else None
        if tu is not None:
            try:
                datetime.fromtimestamp(tu, TZ)
            except (ValueError, OverflowError, OSError):
                tu = None
        size = 0
        for d in depots.values():
            man = d.get("manifests") if isinstance(d, dict) else None
            m = man.get(branch) if isinstance(man, dict) else None
            v = m.get("size") if isinstance(m, dict) else None
            if ascii_number(v, 15):
                size += int(v)
        out[app.side] = Build(bid, tu, install_bytes=size or None)
    return out


def manifest_state(acf: str) -> dict:
    try:
        key, state, _ = _parse_object(acf, 0)
        return state if key == "AppState" else {}
    except (ValueError, StopIteration):
        return {}


def manifest_buildid(acf: str) -> str | None:
    bid = manifest_state(acf).get("buildid")
    return bid if valid_buildid(bid) else None


# ---------------------------------------------------------------------------------------------------------------
# time and text

def local_time(ts: float) -> str:
    d = datetime.fromtimestamp(ts, TZ)
    return f"{d.hour % 12 or 12}:{d.minute:02d} {'AM' if d.hour < 12 else 'PM'} {d.tzname()}"


def when_text(ts: int | None, now: datetime) -> str:
    if not ts:
        return "at a time Steam did not give"
    d, n = datetime.fromtimestamp(ts, TZ), now.astimezone(TZ)
    day = "" if d.date() == n.date() else f"{d.strftime('%b')} {d.day}, "
    return f"at {day}{local_time(ts)}"


def one_line(s: str) -> str:
    return re.sub(r"[\t\r\n]+", " ", s).strip()


def parse_seconds(s: str) -> int:
    total, units = 0, {"": 1, "s": 1, "sec": 1, "m": 60, "min": 60, "h": 3600, "hr": 3600}
    for num, unit in re.findall(r"(\d+)\s*([a-z]*)", s.strip().lower()):
        total += int(num) * units[unit]
    return total


# ---------------------------------------------------------------------------------------------------------------
# steamcmd

def steam_env(cfg: Config) -> dict[str, str]:
    """A clean environment: HOME and the XDG folders inside the private Steam HOME, nothing else of the session."""
    h = cfg.steam_home
    return {"HOME": str(h), "PATH": "/usr/local/bin:/usr/bin:/bin", "LANG": "C.UTF-8", "TERM": "dumb",
            "XDG_DATA_HOME": str(h / ".local/share"), "XDG_CONFIG_HOME": str(h / ".config"),
            "XDG_CACHE_HOME": str(h / ".cache"), "USER": os.environ.get("USER", "steam")}


def query_args(cfg: Config) -> list[str]:
    a = ["+@NoPromptForPassword", "1", "+login", "anonymous", "+app_info_update", "1"]
    for app in APPS:
        a += ["+app_info_print", app.id]
    return a + ["+quit"]


def fetch_args(cfg: Config, target: Path) -> list[str]:
    return ["+@NoPromptForPassword", "1", "+@sSteamCmdForcePlatformType", "windows", "+force_install_dir", str(target),
            "+login", "anonymous", "+app_info_update", "1", "+app_update", SERVER.id, "validate", "+quit"]


def run_steamcmd(cfg: Config, args: list[str], timeout: int, out) -> int:
    """Runs steamcmd (its own process group, killed whole on timeout) with stdout+stderr into `out` (a file)."""
    cfg.steam_home.mkdir(parents=True, exist_ok=True)
    p = subprocess.Popen([cfg.steamcmd, *args], env=steam_env(cfg), cwd=cfg.steam_home, stdin=subprocess.DEVNULL,
                         stdout=out, stderr=subprocess.STDOUT, start_new_session=True)
    try:
        return p.wait(timeout=timeout)
    except subprocess.TimeoutExpired:
        try:
            os.killpg(p.pid, signal.SIGKILL)
        except ProcessLookupError:
            pass
        p.wait()
        raise


def steam_query(cfg: Config, save_raw: Path | None = None) -> str:
    """The public app info of both apps, as steamcmd prints it."""
    cfg.check()
    if cfg.drop_appinfo_cache:
        # steamcmd can print a stale cached app info; dropping its cache (in the private HOME only) forces a fresh one
        (cfg.steam_home / ".steam/appcache/appinfo.vdf").unlink(missing_ok=True)
    with tempfile.TemporaryFile() as out:
        try:
            run_steamcmd(cfg, query_args(cfg), cfg.poll_timeout, out)
        except subprocess.TimeoutExpired:
            raise QueryError(f"steamcmd timed out after {cfg.poll_timeout} s") from None
        except OSError as e:
            raise QueryError(f"cannot start {cfg.steamcmd}: {e.strerror or e}") from None
        out.seek(0)
        raw = out.read(16 << 20).decode("utf-8", "replace")
    if save_raw:
        save_raw.parent.mkdir(parents=True, exist_ok=True)
        save_raw.write_text(raw)
    return raw


def steam_fetch(cfg: Config, target: Path, log: Path) -> None:
    """Anonymous `app_update 2278520 validate` into target; a second run when the first did not report success (a
    first run can stop at "Missing configuration" or a SteamCMD self-update)."""
    target.mkdir(parents=True, exist_ok=True)
    last = ""
    for attempt in (1, 2):
        with open(log, "ab") as out:
            start = out.tell()
            out.write(f"== steamcmd run {attempt}: {' '.join(fetch_args(cfg, target))}\n".encode())
            out.flush()
            try:
                code = run_steamcmd(cfg, fetch_args(cfg, target), cfg.fetch_timeout, out)
            except subprocess.TimeoutExpired:
                raise FetchError(f"steamcmd timed out after {cfg.fetch_timeout // 60} min") from None
            except OSError as e:
                raise FetchError(f"cannot start {cfg.steamcmd}: {e.strerror or e}") from None
            out.write(f"== exit {code}\n".encode())
        with open(log, "rb") as f:
            f.seek(start)
            text = strip_ansi(f.read().decode("utf-8", "replace"))
        if code == 0 and SUCCESS.format(SERVER.id) in text:
            return
        errs = [l.strip() for l in text.splitlines() if "ERROR!" in l or "Error!" in l]
        last = errs[-1] if errs else f"steamcmd exited {code} without reporting success"
    raise FetchError(last)


# ---------------------------------------------------------------------------------------------------------------
# KilnBot

def read_token(path: Path) -> str | None:
    try:
        lines = path.read_text().splitlines()
    except OSError:
        return None
    for l in lines:
        l = l.strip()
        if l.startswith("export "):
            l = l[7:].strip()
        if l.startswith("KILNBOT_TOKEN="):
            v = l.split("=", 1)[1].strip().strip('"').strip("'")
            return v or None
    return None


def discord_payload(content: str, nonce: str | None = None) -> dict:
    """A message that can never ping: no mention is parsed, and every @ is broken with a zero-width space."""
    c = content.replace("@", "@​")
    if len(c) > 2000:
        c = c[:1999] + "…"
    payload = {"content": c, "allowed_mentions": {"parse": []}}
    if nonce:
        payload.update(nonce=nonce, enforce_nonce=True)
    return payload


def post_discord(token: str, channel: str, payload: dict, urlopen=urllib.request.urlopen,
                 timeout: int = 15) -> tuple[bool, bool, str]:
    """(sent, worth retrying, detail). The detail never carries the token or the server's text."""
    req = urllib.request.Request(f"{DISCORD_API}/channels/{channel}/messages", data=json.dumps(payload).encode(),
                                 method="POST", headers={"Authorization": f"Bot {token}",
                                                         "Content-Type": "application/json",
                                                         "User-Agent": "DiscordBot (kiln-steam-watch, 1)"})
    try:
        with urlopen(req, timeout=timeout) as r:
            r.read()
            return True, False, f"HTTP {getattr(r, 'status', 200)}"
    except urllib.error.HTTPError as e:
        e.close()
        return False, e.code == 429 or e.code >= 500, f"HTTP {e.code}"
    except (urllib.error.URLError, OSError, ValueError) as e:
        # http.client's invalid-header ValueError includes the header value (and thus the token).
        return False, True, f"network error ({type(e).__name__})"


# ---------------------------------------------------------------------------------------------------------------
# files

class Lock:
    def __init__(self, path: Path):
        self.path, self.fd = path, None

    def __enter__(self) -> bool:
        self.fd = os.open(self.path, os.O_RDWR | os.O_CREAT, 0o644)
        try:
            fcntl.flock(self.fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
            return True
        except BlockingIOError:
            os.close(self.fd)
            self.fd = None
            return False

    def __exit__(self, *a):
        if self.fd is not None:
            os.close(self.fd)
            self.fd = None


def sync_dir(path: Path) -> None:
    fd = os.open(path, os.O_RDONLY | os.O_DIRECTORY)
    try:
        os.fsync(fd)
    finally:
        os.close(fd)


def write_atomic(path: Path, text: str) -> None:
    tmp = path.with_name(f".{path.name}.tmp-{os.getpid()}")
    with open(tmp, "w") as f:
        f.write(text)
        f.flush()
        os.fsync(f.fileno())
    os.replace(tmp, path)
    sync_dir(path.parent)


def tree_size(p: Path) -> int:
    total = 0
    for dirpath, _, files in os.walk(p):
        for f in files:
            try:
                total += os.lstat(os.path.join(dirpath, f)).st_size
            except OSError:
                pass
    return total


def existing_parent(p: Path) -> Path:
    while not p.exists() and p != p.parent:
        p = p.parent
    return p


def sha256_file(p: Path) -> str:
    h = hashlib.sha256()
    with open(p, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


# ---------------------------------------------------------------------------------------------------------------
# the watcher

@dataclass
class Report:
    skipped: bool = False
    builds: dict = field(default_factory=dict)
    lines: list = field(default_factory=list)
    events: list = field(default_factory=list)


def new_state() -> dict:
    return {"version": 1, "apps": {}, "fetch": {}, "outbox": [], "pending_alert": {}}


class Watcher:
    def __init__(self, cfg: Config, *, query: Callable[[], str] | None = None,
                 fetcher: Callable[[Path, Path], None] | None = None,
                 poster: Callable[[dict], tuple[bool, bool, str]] | None = None,
                 disk_free: Callable[[Path], int] | None = None,
                 now: Callable[[], datetime] | None = None, save_raw: Path | None = None):
        self.cfg = cfg
        self.save_raw = save_raw
        self.query = query or self.query_steam
        self.fetcher = fetcher or (lambda target, log: steam_fetch(cfg, target, log))
        self.poster = poster
        self.disk_free = disk_free or (lambda p: shutil.disk_usage(existing_parent(p)).free)
        self.now = now or (lambda: datetime.now(timezone.utc))
        self.dry = self.no_fetch = False

    def query_steam(self) -> str:
        if self.dry:
            # A dry poll must not invalidate the real poll's cache or race its download through a shared HOME.
            with tempfile.TemporaryDirectory(prefix="kiln-steam-watch-dry-") as home:
                return steam_query(replace(self.cfg, steam_home=Path(home)))
        return steam_query(self.cfg, self.save_raw)

    # -- logging / alerts ---------------------------------------------------------------------------------------
    def rel(self, p: Path) -> str:
        """A path for alerts: relative to the kiln-wave root when inside it (sessions know the root)."""
        try:
            return str(Path(p).relative_to(self.cfg.root))
        except ValueError:
            return str(p)

    def stamp(self) -> str:
        return self.now().astimezone(TZ).isoformat(timespec="seconds")

    def log(self, msg: str) -> None:
        d = self.now().astimezone(TZ)
        line = f"{d:%Y-%m-%d} {d.hour % 12 or 12}:{d:%M:%S} {'AM' if d.hour < 12 else 'PM'} {one_line(msg)}"
        print(line, flush=True)
        if self.dry:
            return
        lf = self.cfg.log_file
        try:
            if lf.exists() and lf.stat().st_size + len(line) + 1 > self.cfg.log_max_bytes:
                os.replace(lf, lf.with_name(lf.name + ".1"))
            with open(lf, "a") as f:
                f.write(line + "\n")
        except OSError:
            pass

    def alert(self, state: dict, rep: Report, kind: str, side: str, build: str | None, text: str) -> None:
        text = one_line(text)
        rep.events.append((kind, side, build or "-", text))
        if self.dry:
            rep.lines.append(f"would alert {kind} {side} {build or '-'}: {text}")
            return
        line = f"{self.stamp()}\t{kind}\t{side}\t{build or '-'}\t{text}\n"
        state["pending_alert"] = {"line": line, "content": f"Steam build watch: {text}", "created": self.stamp(),
                                  "nonce": hashlib.sha256(line.encode()).hexdigest()[:24]}
        # Journal the event AND its updated app/fetch state before the append-only side effect.
        self.save_state(state)
        self.finish_alert(state)
        self.log(f"alert {kind} {side} {build or '-'}: {text}")

    def finish_alert(self, state: dict) -> None:
        pending = state["pending_alert"]
        if not pending or self.dry:
            return
        self.cfg.inbox.parent.mkdir(parents=True, exist_ok=True)
        with open(self.cfg.inbox, "a+") as f:
            f.seek(0)
            found, last = False, ""
            for line in f:
                found |= line == pending["line"]
                last = line
            if not found:
                if last and not last.endswith("\n"):
                    f.write("\n")  # keep a torn append separate; never truncate the inbox
                f.write(pending["line"])
                f.flush()
                os.fsync(f.fileno())
        sync_dir(self.cfg.inbox.parent)
        if self.cfg.discord != "off":
            box = state["outbox"]
            if not any(m.get("nonce") == pending["nonce"] for m in box):
                box.append({k: pending[k] for k in ("content", "created", "nonce")} | {"attempts": 0})
            while len(box) > self.cfg.max_outbox:
                box.pop(0)
        state["pending_alert"] = {}
        self.save_state(state)

    def flush_outbox(self, state: dict) -> None:
        box = state["outbox"]
        if self.dry or not box:
            return
        cfg = self.cfg
        if cfg.discord == "off":
            box.clear()
            return
        if cfg.discord == "dry":
            with open(cfg.discord_dry_file, "a") as f:
                for m in box:
                    f.write(json.dumps({"channel": cfg.channel, "payload": discord_payload(m["content"], m.get("nonce"))}) + "\n")
            box.clear()
            return
        poster = self.poster
        if poster is None:
            token = read_token(cfg.token_file)
            if token is None:
                poster = lambda payload: (False, False, f"no KILNBOT_TOKEN in {cfg.token_file}")  # noqa: E731
            else:
                poster = lambda payload: post_discord(token, cfg.channel, payload)  # noqa: E731
        while box:
            m = box[0]
            ok, retry, detail = poster(discord_payload(m["content"], m.get("nonce")))
            if ok:
                box.pop(0)
                continue
            m["attempts"] += 1
            m["last_error"] = detail
            if m["attempts"] >= cfg.max_post_attempts:
                box.pop(0)
                self.log(f"gave up posting to Discord after {m['attempts']} tries ({detail}); the inbox line stays: "
                         f"{m['content'][:120]}")
                continue
            self.log(f"Discord post failed ({detail}); {'retrying' if retry else 'will try again'} next poll")
            break

    # -- state --------------------------------------------------------------------------------------------------
    def load_state(self) -> dict:
        f = self.cfg.state_file
        try:
            st = json.loads(f.read_text())
            if not isinstance(st, dict):
                raise ValueError("not an object")
        except FileNotFoundError:
            return new_state()
        except (ValueError, OSError) as e:
            if not self.dry:
                aside = f.with_name(f"state.json.bad-{int(time.time())}")
                os.replace(f, aside)
                self.log(f"state file unreadable ({e}); kept aside as {aside.name}, starting fresh")
            return new_state()
        base = new_state()
        for k, v in base.items():
            if not isinstance(st.get(k), type(v)):
                st[k] = v
        for app in APPS:
            a = st["apps"].get(app.side)
            if not isinstance(a, dict):
                st["apps"].pop(app.side, None)
            elif not valid_buildid(a.get("buildid")):
                a["buildid"] = None
        return st

    def save_state(self, state: dict) -> None:
        if self.dry:
            return
        fetch = state["fetch"]
        while len(fetch) > self.cfg.keep_fetch_states:
            fetch.pop(next(iter(fetch)))
        write_atomic(self.cfg.state_file, json.dumps(state, indent=1, sort_keys=True) + "\n")

    # -- one poll -----------------------------------------------------------------------------------------------
    def run(self, dry_run: bool = False, retry_fetch: bool = False, no_fetch: bool = False) -> Report:
        """One poll. dry_run: write nothing (state, inbox, posts, downloads); no_fetch: never download."""
        self.cfg.check()
        rep = Report()
        self.dry, self.no_fetch = dry_run, no_fetch
        if dry_run:
            return self._run(rep, retry_fetch)
        self.cfg.state_dir.mkdir(parents=True, exist_ok=True)
        with Lock(self.cfg.lock_file) as got:
            if not got:
                self.log("another poll holds the lock; skipped")
                rep.skipped = True
                return rep
            return self._run(rep, retry_fetch)

    def _run(self, rep: Report, retry_fetch: bool) -> Report:
        state = self.load_state()
        self.finish_alert(state)
        try:
            text = self.query()
            builds = read_builds(text, self.cfg.branch)
            if not self.dry:
                try:
                    write_atomic(self.cfg.last_raw_file, text)
                except OSError:
                    pass
        except (QueryError, OSError) as e:
            builds = {app.side: Build(None, None, str(e)) for app in APPS}
        rep.builds = builds
        state["last_poll"] = self.stamp()
        for app in APPS:
            self.check_app(state, rep, app, builds[app.side])
        self.save_state(state)
        self.flush_outbox(state)
        self.save_state(state)
        before = len(state["outbox"])
        self.ensure_server(state, rep, retry_fetch)
        self.save_state(state)
        if len(state["outbox"]) > before:
            self.flush_outbox(state)
            self.save_state(state)
        if self.hand_on(state, rep):
            self.flush_outbox(state)
            self.save_state(state)
        for app in APPS:
            b = builds[app.side]
            msg = (f"{app.side}: {self.cfg.branch} build {b.buildid} (Steam updated it {when_text(b.timeupdated, self.now())})"
                   if b.buildid else f"{app.side}: unreadable: {b.error}")
            rep.lines.append(msg)
        if self.dry or self.no_fetch:
            for l in rep.lines:
                print(l)
        return rep

    def known(self, app: App, build: str) -> bool:
        return valid_buildid(build) and (self.cfg.binaries / f"{app.side}-{build}" / app.exe).is_file()

    def check_app(self, state: dict, rep: Report, app: App, b: Build) -> None:
        a = state["apps"].setdefault(app.side, {})
        for k, v in (("buildid", None), ("timeupdated", None), ("fail_streak", 0), ("fail_alerted", False)):
            a.setdefault(k, v)
        if b.error:
            a["fail_streak"] += 1
            a["last_error"] = b.error
            if not a.get("fail_since"):
                a["fail_since"] = self.stamp()
            self.log(f"{app.side}: cannot read the build id ({a['fail_streak']} in a row): {b.error}")
            if a["fail_streak"] >= self.cfg.fail_alert_after and not a["fail_alerted"]:
                a["fail_alerted"] = True
                self.alert(state, rep, "watch-failing", app.side, a["buildid"],
                           f"cannot read the {app.name}'s build id from Steam ({a['fail_streak']} polls in a row): "
                           f"{b.error}. It keeps trying; no new alert until it reads one again. Last known build: "
                           f"{a['buildid'] or 'none'}.")
            return
        recovered = a["fail_alerted"]
        a.update(fail_streak=0, fail_alerted=False, last_error=None, fail_since=None, last_ok=self.stamp())
        if recovered:
            self.alert(state, rep, "watch-ok", app.side, b.buildid,
                       f"reads the {app.name}'s build id again: {self.cfg.branch} build {b.buildid}.")
        old = a["buildid"]
        a["timeupdated"] = b.timeupdated
        a["install_bytes"] = b.install_bytes
        if old == b.buildid:
            return
        a["buildid"] = b.buildid
        a["changed_at"] = self.stamp()
        have = self.known(app, b.buildid)
        if old is None and have:
            self.log(f"{app.side}: first poll, {self.cfg.branch} build {b.buildid} is already in {self.cfg.binaries}")
            return
        when = when_text(b.timeupdated, self.now())
        head = (f"{app.name} (app {app.id}): new {self.cfg.branch} build {b.buildid}, was {old or 'not seen before'}; "
                f"Steam updated it {when}.")
        if app is SERVER:
            tail = (f"Already in {self.rel(self.cfg.binaries)}/server-{b.buildid}; nothing to fetch." if have else
                    f"Fetching it anonymously into {self.rel(self.cfg.steam_dir)}/server-{b.buildid}; the exe goes read-only to "
                    f"{self.rel(self.cfg.binaries)}/server-{b.buildid}.")
        else:
            tail = "Not fetched: the client exe comes from the owner's PC copy."
            if have:
                tail += f" {self.rel(self.cfg.binaries)}/client-{b.buildid} already exists."
        self.alert(state, rep, "new-build", app.side, b.buildid, f"{head} {tail}")

    # -- the server fetch ---------------------------------------------------------------------------------------
    def installed_ok(self, inst: Path, build: str | None = None) -> str | None:
        """The install's build id when inst holds a complete server install (of `build`, when given)."""
        try:
            state = manifest_state((inst / "steamapps" / f"appmanifest_{SERVER.id}.acf").read_text(errors="replace"))
            got = state.get("buildid")
        except OSError:
            return None
        if state.get("StateFlags") != "4" or not valid_buildid(got) or not (inst / SERVER.exe).is_file() or (build and got != build):
            return None
        return got

    def estimate_bytes(self) -> int:
        best = None
        if self.cfg.steam_dir.is_dir():
            for d in self.cfg.steam_dir.iterdir():
                if d.is_dir() and re.fullmatch(r"server-\d+", d.name) and (d / SERVER.exe).is_file():
                    if best is None or d.stat().st_mtime > best.stat().st_mtime:
                        best = d
        return tree_size(best) if best else self.cfg.default_install_bytes

    def prune_fetch_logs(self) -> None:
        logs = sorted(self.cfg.state_dir.glob("fetch-server-*.log"), key=lambda p: p.stat().st_mtime)
        for p in logs[:-self.cfg.keep_fetch_logs]:
            p.unlink(missing_ok=True)

    def hold_fetch(self, state: dict, rep: Report, build: str, why: str) -> None:
        f = state["fetch"][build]
        f["status"], f["last_error"] = "held", why
        self.log(f"server {build}: fetch held: {why}")
        if not f.get("held_alerted"):
            f["held_alerted"] = True
            self.alert(state, rep, "fetch-held", "server", build,
                       f"server build {build} is not fetched yet: {why}. Free some space; it tries again every poll.")

    def ensure_server(self, state: dict, rep: Report, retry_fetch: bool) -> None:
        cfg = self.cfg
        build = state["apps"].get(SERVER.side, {}).get("buildid")
        if not valid_buildid(build):
            return
        f = state["fetch"].get(build)
        if self.known(SERVER, build) and (not f or f["status"] == "done"):
            return
        f = state["fetch"].setdefault(build, {"status": "pending", "attempts": 0})
        if f["status"] == "done":
            return
        if f["status"] == "failed":
            if not retry_fetch:
                return
            f.update(status="pending", attempts=0)
        resume_build = f.get("actual") if valid_buildid(f.get("actual")) else build
        inst = cfg.steam_dir / f"server-{resume_build}"
        partial = cfg.steam_dir / f"server-{build}.partial"
        if self.dry or self.no_fetch:
            rep.lines.append(f"would fetch server build {build} into {inst} (anonymous steamcmd) and copy the exe to "
                             f"{cfg.binaries}/server-{build}")
            return
        requested, actual, fetched_min = build, self.installed_ok(inst, resume_build), None
        log = cfg.state_dir / f"fetch-server-{build}.log"
        if actual is None:
            if not partial.exists() and cfg.steam_dir.is_dir():
                # an unfinished fetch of an earlier build: steamcmd updates it to this build (less to download and
                # no ~8 GB folder left behind)
                for other in sorted(cfg.steam_dir.glob("server-*.partial")):
                    if other.is_dir():
                        os.replace(other, partial)
                        self.log(f"server {build}: reusing the unfinished {other.name} as {partial.name}")
                        break
            size = state["apps"][SERVER.side].get("install_bytes")
            size = size if isinstance(size, int) and size > 0 else self.estimate_bytes()
            # Stale, sparse or preallocated partial files do not prove any reusable download bytes. Steam may need
            # a full new install alongside them. Conservatively budget the full size, even on a resumed fetch.
            need = size + cfg.reserve_bytes
            free = self.disk_free(cfg.steam_dir)
            if free < need:
                why = (f"only {free / GIB:.1f} GiB free on {existing_parent(cfg.steam_dir)}, a server install needs "
                       f"about {need / GIB:.1f} GiB with the {cfg.reserve_bytes / GIB:.0f} GiB reserve")
                self.hold_fetch(state, rep, build, why)
                return
            cfg.steam_dir.mkdir(parents=True, exist_ok=True)
            f["attempts"] += 1
            f["status"], f["started"] = "fetching", self.stamp()
            self.save_state(state)
            self.log(f"server {build}: fetching (try {f['attempts']} of {cfg.max_fetch_attempts}) into {partial}")
            t0 = time.monotonic()
            try:
                self.fetcher(partial, log)
                actual = self.installed_ok(partial)
                if actual is None:
                    raise FetchError(f"steamcmd finished but {partial} has no {SERVER.exe} or appmanifest build id")
            except (FetchError, OSError) as e:
                f["last_error"] = one_line(str(e))
                self.prune_fetch_logs()
                if f["attempts"] >= cfg.max_fetch_attempts:
                    f["status"] = "failed"
                    self.alert(state, rep, "fetch-failed", "server", build,
                               f"server build {build} could not be fetched after {f['attempts']} tries: {f['last_error']}. "
                               f"Log: {self.rel(log)}. Run steam_watch.py poll --retry-fetch to try again.")
                else:
                    f["status"] = "pending"
                    self.log(f"server {build}: fetch failed ({f['last_error']}); trying again next poll")
                return
            fetched_min = max(1, round((time.monotonic() - t0) / 60))
            inst = cfg.steam_dir / f"server-{actual}"
            if inst.exists():
                self.log(f"server {actual}: {inst} exists already; the new install stays in {partial}")
                inst = partial
            else:
                os.replace(partial, inst)
        f.update(actual=actual, install=str(inst))
        self.save_state(state)
        copy_bytes = sum((inst / name).stat().st_size for name in (SERVER.exe, *EXTRA_FILES) if (inst / name).is_file())
        copy_need = copy_bytes + cfg.reserve_bytes + 65536  # SOURCE.txt and directory metadata
        copy_free = self.disk_free(cfg.binaries)
        if not self.known(SERVER, actual) and copy_free < copy_need:
            self.hold_fetch(state, rep, build,
                            f"only {copy_free / GIB:.1f} GiB free for the binaries copy; it needs about "
                            f"{copy_need / GIB:.1f} GiB with the {cfg.reserve_bytes / GIB:.0f} GiB reserve")
            return
        try:
            out, sha = self.copy_binaries(inst, actual, requested, log)
        except OSError as e:
            f["status"], f["last_error"] = "pending", f"copy failed: {e}"
            self.log(f"server {actual}: copy to binaries failed ({e}); trying again next poll")
            return
        f.update(status="done", actual=actual, sha256=sha, finished=self.stamp(), install=str(inst))
        if os.access(cfg.after_fetch, os.X_OK):
            f["after"] = "due"
        self.prune_fetch_logs()
        how = f"fetched in about {fetched_min} min" if fetched_min else f"copied from the existing install {self.rel(inst)}"
        note = "" if actual == requested else f" Steam's public branch said {requested} when the fetch started."
        self.alert(state, rep, "fetched", "server", actual,
                   f"server build {actual} {how}: {self.rel(out / SERVER.exe)} (sha256 {sha[:16]}), read-only, static analysis only "
                   f"(never run). Install: {self.rel(inst)}.{note}")

    def hand_on(self, state: dict, rep: Report) -> bool:
        """after-fetch gets each build that is due, the oldest first and one at a time. It runs beside the polls, which go on: a later one tells how
        it ended. Whether there is something to tell."""
        cfg, told = self.cfg, False
        if self.dry or self.no_fetch:
            return False
        for f in state["fetch"].values():
            if f.get("after") not in ("due", "begun"):
                continue
            build = f["actual"]
            log, answer = cfg.state_dir / f"after-{build}.log", cfg.state_dir / f"after-{build}.code"
            minutes, code = cfg.after_timeout / 60, ""
            if f["after"] == "due":
                f.update(after="begun", after_began=self.stamp())  # written before it starts: it is not started at every poll, whatever becomes of this one
                self.save_state(state)
                answer.unlink(missing_ok=True)
                self.log(f"server {build}: {self.rel(cfg.after_fetch)} takes it on")
                why = self.start_after(build, f["install"], log, answer)
                if not why:
                    return told
                how = f"does not start: {why}"
            elif answer.is_file():
                code = answer.read_text().strip()
                said = log.read_text(errors="replace").strip().splitlines() if log.is_file() else []
                how = f"ended with {code}" + (f": {said[-1][:300]}" if said else " and said nothing")
            elif (self.now() - datetime.fromisoformat(f["after_began"])).total_seconds() > cfg.after_timeout + 300:
                how = f"gave no answer: it was ended after {minutes:.0f} min, or the machine was restarted meanwhile"
            else:
                return told  # at work
            f["after"], told = "done" if code == "0" else "failed", True
            self.alert(state, rep, "handed-on" if code == "0" else "not-handed-on", "server", build,
                       f"server build {build}: after-fetch {how}. Log: {self.rel(log)}." + ("" if code == "0" else " It is not tried again by itself."))
        return told

    def start_after(self, build: str, install: str, log: Path, answer: Path) -> str:
        """Starts after-fetch in a unit of its own, which ends it at its time with all that it started. Why it could not be started, or ""."""
        cfg = self.cfg
        script = 'code=0; "$1" "$2" "$3" >"$4" 2>&1 </dev/null || code=$?; echo $code >"$5.new" && mv "$5.new" "$5"'
        try:
            r = subprocess.run([*cfg.after_unit, f"--unit=kiln-after-fetch-{build}", f"--property=RuntimeMaxSec={cfg.after_timeout}", "/bin/sh", "-c", script, "after-fetch",
                                str(cfg.after_fetch), build, install, str(log), str(answer)], stdin=subprocess.DEVNULL, capture_output=True, text=True, timeout=60)
        except (OSError, subprocess.TimeoutExpired) as e:
            return str(e)
        return "" if r.returncode == 0 else one_line(r.stderr)[-300:] or f"{cfg.after_unit[0]} ended with {r.returncode}"

    def copy_binaries(self, inst: Path, actual: str, requested: str, log: Path) -> tuple[Path, str]:
        cfg = self.cfg
        out = cfg.binaries / f"server-{actual}"
        if (out / SERVER.exe).is_file():
            return out, sha256_file(out / SERVER.exe)
        cfg.binaries.mkdir(parents=True, exist_ok=True)
        tmp = cfg.binaries / f".server-{actual}.tmp-{os.getpid()}"
        if tmp.exists():
            shutil.rmtree(tmp)
        tmp.mkdir()
        sums = []
        for name in (SERVER.exe, *EXTRA_FILES):
            src = inst / name
            if not src.is_file():
                continue
            shutil.copyfile(src, tmp / name)
            os.chmod(tmp / name, 0o444)
            sums.append(f"{name} sha256 {sha256_file(tmp / name)}")
        d = self.now().astimezone(TZ)
        said = "" if actual == requested else f"; Steam's public branch said {requested} when the fetch started"
        (tmp / "SOURCE.txt").write_text(
            f"Copied read-only {d:%Y-%m-%d} {d.hour % 12 or 12}:{d:%M} {'AM' if d.hour < 12 else 'PM'} {d.tzname()} by "
            f"tools/steam-watch/steam_watch.py from {inst}/ (anonymous steamcmd, app {SERVER.id}, appmanifest buildid "
            f"{actual}{said}; private HOME {cfg.steam_home}; log {log}). Static analysis only: never run.\n"
            + "".join(s + "\n" for s in sums))
        os.chmod(tmp / "SOURCE.txt", 0o444)
        for p in tmp.iterdir():
            with open(p, "rb") as f:
                os.fsync(f.fileno())
        sync_dir(tmp)
        # Also replaces an existing EMPTY directory atomically. A nonempty incomplete directory is held, never
        # merged file by file: exposing the exe before SOURCE.txt would turn a crashed copy into a false done marker.
        os.replace(tmp, out)
        sync_dir(cfg.binaries)
        return out, sha256_file(out / SERVER.exe)


# ---------------------------------------------------------------------------------------------------------------
# CLI

UNITS = ("kiln-steam-watch.service", "kiln-steam-watch.timer")


def cmd_status(cfg: Config) -> int:
    try:
        st = json.loads(cfg.state_file.read_text())
    except (OSError, ValueError) as e:
        print(f"no state yet ({cfg.state_file}: {e})")
        return 1
    print(f"last poll {st.get('last_poll')}; state {cfg.state_file}; inbox {cfg.inbox}")
    for side, a in sorted(st.get("apps", {}).items()):
        print(f"  {side}: build {a.get('buildid')} (Steam updated {when_text(a.get('timeupdated'), datetime.now(timezone.utc))}), "
              f"last read {a.get('last_ok')}" + (f", failing x{a['fail_streak']}: {a.get('last_error')}" if a.get("fail_streak") else ""))
    for b, f in st.get("fetch", {}).items():
        print(f"  fetch {b}: {f.get('status')} (tries {f.get('attempts')})" + (f": {f.get('last_error')}" if f.get("last_error") else ""))
    print(f"  queued posts: {len(st.get('outbox', []))}")
    return 0


def cmd_install(lib_dir: Path, unit_dir: Path) -> int:
    here = Path(__file__).resolve().parent
    lib_dir.mkdir(parents=True, exist_ok=True)
    unit_dir.mkdir(parents=True, exist_ok=True)
    shutil.copyfile(here / "steam_watch.py", lib_dir / "steam_watch.py")
    os.chmod(lib_dir / "steam_watch.py", 0o755)
    for u in UNITS:
        shutil.copyfile(here / "systemd" / u, unit_dir / u)
        os.chmod(unit_dir / u, 0o644)
    print(f"copied steam_watch.py to {lib_dir} and {', '.join(UNITS)} to {unit_dir}. Not enabled. To start polling:\n"
          f"  systemctl --user daemon-reload && systemctl --user enable --now kiln-steam-watch.timer")
    return 0


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("command", nargs="?", default="poll", choices=("poll", "status", "install"))
    ap.add_argument("--root", type=Path, default=Path(os.environ.get("KILN_STEAM_WATCH_ROOT", DEFAULT_ROOT)),
                    help="the kiln-wave folder (default %(default)s); the other folders default inside it")
    for opt in ("state-dir", "steam-home", "steam-dir", "binaries", "inbox", "token-file"):
        ap.add_argument(f"--{opt}", type=Path)
    ap.add_argument("--steamcmd", default="steamcmd")
    ap.add_argument("--branch", default="public")
    ap.add_argument("--discord", choices=("on", "dry", "off"), default="on")
    ap.add_argument("--channel", default=CHANNEL)
    ap.add_argument("--dry-run", action="store_true", help="ask Steam, print what would happen, write nothing")
    ap.add_argument("--fixture", type=Path, help="read this recorded app_info_print output instead of asking Steam")
    ap.add_argument("--save-raw", type=Path, help="also save steamcmd's raw app info output here")
    ap.add_argument("--retry-fetch", action="store_true", help="try a server fetch again after it failed 3 times")
    ap.add_argument("--keep-appinfo-cache", action="store_true", help="do not drop steamcmd's appinfo.vdf cache first")
    ap.add_argument("--lib-dir", type=Path, default=_owner_home() / ".local/lib/kiln-steam-watch")
    ap.add_argument("--unit-dir", type=Path, default=_owner_home() / ".config/systemd/user")
    a = ap.parse_args(argv)
    cfg = Config.for_root(a.root)
    for opt in ("state_dir", "steam_home", "steam_dir", "binaries", "inbox", "token_file"):
        if getattr(a, opt) is not None:
            setattr(cfg, opt, getattr(a, opt))
    cfg.steamcmd, cfg.branch, cfg.discord, cfg.channel = a.steamcmd, a.branch, a.discord, a.channel
    cfg.drop_appinfo_cache = not a.keep_appinfo_cache
    try:
        cfg.check()
        if a.command == "status":
            return cmd_status(cfg)
        if a.command == "install":
            cfg.checked_path(a.lib_dir)
            cfg.checked_path(a.unit_dir)
            return cmd_install(a.lib_dir, a.unit_dir)
        if a.fixture:
            cfg.checked_path(a.fixture.absolute())
        if a.save_raw and not a.dry_run:
            cfg.checked_path(a.save_raw.absolute())
    except ConfigError as e:
        print(f"steam_watch: {e}", file=sys.stderr)
        return 2
    kw: dict = {"save_raw": None if a.dry_run else a.save_raw}
    if a.fixture:
        text = a.fixture.read_text(errors="replace")
        kw["query"] = lambda: text
        if cfg.discord == "on":
            cfg.discord = "dry"  # fixture mode never posts
        real = Config.for_root(DEFAULT_ROOT)
        if not a.dry_run and (cfg.inbox.resolve() == real.inbox.resolve() or cfg.state_dir.resolve() == real.state_dir.resolve()):
            print("steam_watch: --fixture writes a state and an inbox: give --root (a scratch folder) or --dry-run", file=sys.stderr)
            return 2
    Watcher(cfg, **kw).run(dry_run=a.dry_run, retry_fetch=a.retry_fetch, no_fetch=bool(a.fixture))
    return 0


if __name__ == "__main__":
    sys.exit(main())
