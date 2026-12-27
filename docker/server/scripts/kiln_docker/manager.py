# SPDX-License-Identifier: MIT
"""Container lifecycle supervisor: bootstrap, sync, kilnctl run, cron scheduler, control socket, signals, the hold,
manager-state.json, and the control port's daemon (control-port.md section 8)."""

from __future__ import annotations

import argparse
import json
import os
import queue
import secrets
import shutil
import signal
import socket
import subprocess
import sys
import threading
import time
from contextlib import contextmanager
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Callable, Iterator

from . import control
from .backup import (
    BACKUP_NAME_RE,
    create_backup,
    main as backup_main,
    prune_backups,
    read_installed_kiln_version,
    resolve_save_dir,
    restore_backup,
)
from .common import (
    data_dirs,
    env_bool,
    env_int,
    env_str,
    log_error,
    log_info,
    log_warn,
    now_utc,
    now_utc_iso,
    read_json_optional,
    set_log_file,
    write_json_atomic,
)
from .config_sync import (
    config_owner,
    get_instance_name,
    resolve_wine_spec,
    settings_locks,
    sync_config_directory,
    sync_enshrouded_server_json,
    write_kilnctl_instance,
)
from .cron import CronSchedule
from .kilnwarden import sync_kilnwarden
from .mods_sync import (
    change_mods,
    kilnwarden_unit,
    mod_owner,
    mods_in_sync,
    mods_signature,
    sync_modpack,
    sync_mods_directory,
)
from .updater import (
    apply_coordinated_update,
    kiln_half_installed,
    resolve_kilnctl_bin,
    retire_stale_staged_kilnctl,
    warn_if_image_outdated,
)

REFUSAL_EXIT_CODES = (1, 2, 3)
RESTART_EXIT_CODE = 75
HELD_FILE = "held.json"
STATE_FILE = "manager-state.json"
LOG_FILE = Path("logs") / "manager.log"
# answered on the socket's own thread from files and the held state, so they never wait behind an update
FAST_COMMANDS = frozenset({"state", "mods_owner", "config_owner", "settings_locks"})
MAX_SOCKET_CLIENTS = 32
MAX_REQUEST_BYTES = 64 * 1024
SOCKET_WAIT_S = 6 * 3600.0
# an update asked over the socket that brought a new kilnctl: the daemon that asked gets its answer, and is restarted on
# the new kilnctl this long after, so a client following the update's task (the launcher reads it each second) sees how
# it ended before the daemon's restart signs everyone out
CONTROL_RESTART_GRACE_S = 5.0
MAX_BY_CHARS = 128
GE_COMPAT_ROOTS = (
    Path("/usr/share/steam/compatibilitytools.d"),
    Path("/opt/kiln/proton"),
)


def find_wine_bin(environ: dict[str, str] | None = None) -> tuple[str | None, str | None]:
    """Resolve (wine_bin, wineserver_bin) matching the active WINE_SPEC."""
    spec = resolve_wine_spec(environ)
    if spec.startswith("ge:"):
        name = spec[3:].strip()
        for root in GE_COMPAT_ROOTS:
            cand = root / name / "files" / "bin" / "wine"
            if cand.is_file():
                srv = cand.parent / "wineserver"
                return str(cand), str(srv) if srv.is_file() else None
    elif Path(spec).is_file():
        cand = Path(spec)
        srv = cand.parent / "wineserver"
        return str(cand), str(srv) if srv.is_file() else None
    found = shutil.which("wine")
    if found:
        srv = Path(found).parent / "wineserver"
        return found, str(srv) if srv.is_file() else shutil.which("wineserver")
    return None, shutil.which("wineserver")


def _prefix_has_graphics_null(user_reg: Path) -> bool:
    """Return True if user.reg configures [Software\\Wine\\Drivers] \"Graphics\"=\"null\"."""
    if not user_reg.is_file():
        return False
    try:
        text = user_reg.read_text(encoding="utf-8", errors="replace")
    except OSError:
        return False
    in_drivers = False
    for raw in text.splitlines():
        line = raw.strip()
        if line.startswith("["):
            in_drivers = line.lower().startswith("[software\\\\wine\\\\drivers]")
        elif in_drivers and line.lower() == '"graphics"="null"':
            return True
    return False


def _wine_z_path(unix_path: Path) -> str:
    return "Z:" + str(unix_path).replace("/", "\\")


def _prefix_has_steamclient_path(user_reg: Path, server_dir: Path) -> bool:
    if not user_reg.is_file():
        return False
    want_dll = _wine_z_path(server_dir / "steamclient64.dll").replace("\\", "\\\\").lower()
    in_section = False
    for raw in user_reg.read_text(encoding="utf-8", errors="replace").splitlines():
        line = raw.strip()
        if line.startswith("["):
            in_section = line.lower().startswith("[software\\\\valve\\\\steam\\\\activeprocess]")
            continue
        if in_section and '"steamclientdll64"=' in line.lower() and want_dll in line.lower():
            return True
    return False


def is_prefix_ready(prefix_dir: Path, server_dir: Path | None = None) -> bool:
    """Match kilnctl preflight::prefix_check: registry hives, system32, Graphics=null, and native SteamClientDll64."""
    if not prefix_dir.is_dir():
        return False
    for rel in ("system.reg", "user.reg", "drive_c/windows/system32"):
        if not (prefix_dir / rel).exists():
            return False
    if not _prefix_has_graphics_null(prefix_dir / "user.reg"):
        return False
    if server_dir is not None and not _prefix_has_steamclient_path(prefix_dir / "user.reg", server_dir):
        return False
    return True


def default_ensure_prefix(prefix_dir: Path, environ: dict[str, str]) -> None:
    """Initialize or repair a headless Wine prefix with Graphics=null and native SteamClientDll64."""
    server_dir = data_dirs(environ)["server"]
    if is_prefix_ready(prefix_dir, server_dir):
        return
    wine_bin, wineserver_bin = find_wine_bin(environ)
    if not wine_bin:
        log_warn("Could not locate wine binary for prefix initialization; letting kilnctl handle it")
        return
    prefix_dir.mkdir(parents=True, exist_ok=True)
    wine_env = dict(environ)
    for k in ("DISPLAY", "WINESERVER", "WINELOADER", "WINEDLLPATH", "WINEARCH"):
        wine_env.pop(k, None)
    wine_env["WINEPREFIX"] = str(prefix_dir)
    wine_env["WINEDLLOVERRIDES"] = "mshtml=;mscoree=b,n;dinput8=n,b"
    wine_env["PROTON_DISABLE_LSTEAMCLIENT"] = "1"
    wine_env.setdefault("WINEDEBUG", "-all")
    wine_env["WAYLAND_DISPLAY"] = "kiln-no-display"

    need_boot = not all(
        (prefix_dir / rel).exists() for rel in ("system.reg", "user.reg", "drive_c/windows/system32")
    )
    if need_boot:
        wineboot_bin = str(Path(wine_bin).parent / "wineboot")
        cmd = [wineboot_bin, "-i"] if Path(wineboot_bin).is_file() else [wine_bin, "wineboot", "-i"]
        log_info(f"Initializing fresh Wine prefix at {prefix_dir} (headless)...")
        res = subprocess.run(cmd, env=wine_env, capture_output=True, text=True, timeout=180, check=False)
        if res.returncode != 0:
            detail = (res.stderr or res.stdout or "").strip()
            log_warn(f"wineboot --init exited {res.returncode}: {detail}")

    if not _prefix_has_graphics_null(prefix_dir / "user.reg"):
        log_info(f"Setting Wine Graphics=null driver in {prefix_dir}...")
        reg_res = subprocess.run(
            [wine_bin, "reg", "add", r"HKCU\Software\Wine\Drivers", "/v", "Graphics", "/d", "null", "/f"],
            env=wine_env,
            capture_output=True,
            text=True,
            timeout=60,
            check=False,
        )
        if reg_res.returncode != 0:
            detail = (reg_res.stderr or reg_res.stdout or "").strip()
            log_warn(f"wine reg add Graphics=null exited {reg_res.returncode}: {detail}")

    if not _prefix_has_steamclient_path(prefix_dir / "user.reg", server_dir):
        z_srv = _wine_z_path(server_dir)
        log_info(f"Configuring native SteamClientDll64 -> {z_srv}\\steamclient64.dll in {prefix_dir}...")
        reg_ops = [
            (r"HKCU\Software\Valve\Steam\ActiveProcess", "SteamClientDll64", f"{z_srv}\\steamclient64.dll"),
            (r"HKCU\Software\Valve\Steam\ActiveProcess", "SteamClientDll", f"{z_srv}\\steamclient.dll"),
            (r"HKCU\Software\Valve\Steam\ActiveProcess", "SteamPath", z_srv),
            (r"HKCU\Software\Valve\Steam", "SteamPath", z_srv),
        ]
        for key, val_name, val_data in reg_ops:
            reg_res = subprocess.run(
                [wine_bin, "reg", "add", key, "/v", val_name, "/d", val_data, "/f"],
                env=wine_env,
                capture_output=True,
                text=True,
                timeout=60,
                check=False,
            )
            if reg_res.returncode != 0:
                detail = (reg_res.stderr or reg_res.stdout or "").strip()
                log_warn(f"wine reg add {key}\\{val_name} exited {reg_res.returncode}: {detail}")

    if wineserver_bin:
        subprocess.run([wineserver_bin, "-w"], env=wine_env, capture_output=True, timeout=60, check=False)


def default_run_preflight(kilnctl_bin: str, instance: str, environ: dict[str, str]) -> None:
    res = subprocess.run(
        [kilnctl_bin, "preflight", instance],
        env=environ,
        capture_output=True,
        text=True,
        timeout=60,
        check=False,
    )
    if res.returncode != 0:
        detail = (res.stderr or res.stdout or "").strip()
        raise RuntimeError(f"kilnctl preflight {instance} failed (exit {res.returncode}): {detail}")
    if res.stdout.strip():
        for line in res.stdout.strip().splitlines():
            log_info(f"[preflight] {line}")


def _waitstatus_to_exitcode(status: int) -> int:
    if hasattr(os, "waitstatus_to_exitcode"):
        return os.waitstatus_to_exitcode(status)
    if os.WIFSIGNALED(status):
        return -os.WTERMSIG(status)
    if os.WIFEXITED(status):
        return os.WEXITSTATUS(status)
    return 1


def _reap_zombies(
    protected_pid: int | None = None,
    others: dict[int, Callable[[int], None]] | None = None,
) -> int | None:
    """Reap orphaned child processes (PID 1 duties), preserving protected_pid's exit status if caught; another child
    the manager watches (the control port's daemon) gets its status through `others[pid]`."""
    protected_rc: int | None = None
    while True:
        try:
            pid, status = os.waitpid(-1, os.WNOHANG)
            if pid == 0:
                break
            if protected_pid is not None and pid == protected_pid:
                protected_rc = _waitstatus_to_exitcode(status)
            elif others and pid in others:
                others[pid](_waitstatus_to_exitcode(status))
        except ChildProcessError:
            break
        except OSError:
            break
    return protected_rc


class _ControlSocketServer(threading.Thread):
    """UNIX domain socket server for coordinating kiln-update / kiln-sync / kiln-backup / restart."""

    def __init__(self, sock_path: Path, dispatch_cb: Callable[[dict[str, Any]], dict[str, Any]]):
        super().__init__(name="kiln-ctl-socket", daemon=True)
        self.sock_path = sock_path
        self.dispatch_cb = dispatch_cb
        self._stop = threading.Event()
        self._srv: socket.socket | None = None
        self._slots = threading.BoundedSemaphore(MAX_SOCKET_CLIENTS)

    def start_listening(self) -> None:
        self.sock_path.parent.mkdir(parents=True, exist_ok=True)
        self.sock_path.unlink(missing_ok=True)
        srv = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        # made 0600 from the start: no moment where another account in the container could connect
        old_umask = os.umask(0o177)
        try:
            srv.bind(str(self.sock_path))
        finally:
            os.umask(old_umask)
        os.chmod(self.sock_path, 0o600)
        srv.listen(8)
        srv.settimeout(0.5)
        self._srv = srv
        self.start()

    def stop_listening(self) -> None:
        self._stop.set()
        if self._srv is not None:
            try:
                self._srv.close()
            except OSError:
                pass
        try:
            self.sock_path.unlink(missing_ok=True)
        except OSError:
            pass

    def run(self) -> None:
        assert self._srv is not None
        while not self._stop.is_set():
            try:
                conn, _ = self._srv.accept()
            except socket.timeout:
                continue
            except OSError:
                break
            # one thread per connection: a long command (an update) never holds up `state` or another caller
            if not self._slots.acquire(blocking=False):
                try:
                    conn.sendall((json.dumps({"ok": False, "why": "busy", "error": "busy: too many manager socket clients"}) + "\n").encode("utf-8"))
                except OSError:
                    pass
                conn.close()
                continue
            threading.Thread(target=self._serve, args=(conn,), name="kiln-ctl-conn", daemon=True).start()

    def _serve(self, conn: socket.socket) -> None:
        try:
            conn.settimeout(600.0)
            raw = b""
            while b"\n" not in raw and len(raw) <= MAX_REQUEST_BYTES:
                chunk = conn.recv(4096)
                if not chunk:
                    break
                raw += chunk
            line, nl, _rest = raw.partition(b"\n")
            resp: dict[str, Any]
            if not nl and len(raw) > MAX_REQUEST_BYTES:
                resp = {"ok": False, "why": "invalid", "error": f"request longer than {MAX_REQUEST_BYTES} bytes"}
            else:
                try:
                    req = json.loads(line.decode("utf-8").strip() or "{}")
                except (UnicodeDecodeError, ValueError):
                    req = None
                    resp = {"ok": False, "why": "invalid", "error": "request is not one line of JSON"}
                else:
                    if not isinstance(req, dict):
                        resp = {"ok": False, "why": "invalid", "error": "request must be a JSON object"}
                    else:
                        resp = self.dispatch_cb(req)
            conn.sendall((json.dumps(resp) + "\n").encode("utf-8"))
        except Exception as exc:
            try:
                conn.sendall((json.dumps({"ok": False, "error": str(exc)}) + "\n").encode("utf-8"))
            except OSError:
                pass
        finally:
            try:
                conn.close()
            except OSError:
                pass
            self._slots.release()


class ServerManager:
    """Supervises the Enshrouded + Kiln server inside the Docker container."""

    def __init__(
        self,
        environ: dict[str, str] | None = None,
        popen_fn: Callable[..., Any] | None = None,
        run_fn: Callable[..., subprocess.CompletedProcess[str]] | None = None,
        ensure_prefix_fn: Callable[[Path, dict[str, str]], None] | None = None,
        preflight_fn: Callable[[str, str, dict[str, str]], None] | None = None,
        update_fn: Callable[..., Any] | None = None,
        backup_fn: Callable[..., Any] | None = None,
        now_fn: Callable[[], datetime] | None = None,
        enable_socket: bool = True,
        control_popen_fn: Callable[..., Any] | None = None,
        control_probe_fn: Callable[..., control.Probe] | None = None,
        restore_fn: Callable[..., Any] | None = None,
    ):
        self.environ = dict(os.environ if environ is None else environ)
        # the control port's password stays out of every child but its daemon (kilnctl, steamcmd, wine, the game):
        # `_control_sync` reads it from here, and the daemon gets it from ControlSettings
        self._control_secrets = {k: self.environ.pop(k) for k in control.SECRET_VARS if k in self.environ}
        self.dirs = data_dirs(self.environ)
        self.instance = get_instance_name(self.environ)
        self.popen_fn = subprocess.Popen if popen_fn is None else popen_fn
        self.run_fn = subprocess.run if run_fn is None else run_fn
        self.ensure_prefix_fn = default_ensure_prefix if ensure_prefix_fn is None else ensure_prefix_fn
        self.preflight_fn = default_run_preflight if preflight_fn is None else preflight_fn
        self.update_fn = apply_coordinated_update if update_fn is None else update_fn
        self.backup_fn = create_backup if backup_fn is None else backup_fn
        self.restore_fn = restore_backup if restore_fn is None else restore_fn
        self.now_fn = now_utc if now_fn is None else now_fn
        self.enable_socket = enable_socket

        self.proc: Any | None = None
        self._reaped_proc_rc: int | None = None
        self._stop_event = threading.Event()
        self._wake_cond = threading.Condition()
        self._cmd_queue: queue.Queue[tuple[dict[str, Any], threading.Event, dict[str, Any]]] = queue.Queue()
        self._sock_server: _ControlSocketServer | None = None

        self._backup_cron = self._parse_optional_cron("BACKUP_CRON", "0 */4 * * *")
        self._update_cron = self._parse_optional_cron("UPDATE_CRON", "")
        self._update_interval_min = env_int("UPDATE_CHECK_INTERVAL_MIN", 0, self.environ, minimum=0)
        self._last_cron_minute: tuple[int, int, int, int, int] | None = None
        self._last_update_check_mono = time.monotonic()

        # manager-state.json: what the control port's daemon shows (host.status, host.state)
        self._state_lock = threading.Lock()
        self._state_doc: dict[str, Any] = {}
        self._phase: str | None = None
        self._task: str | None = None
        self._stage: str | None = None
        self._message: str | None = None
        self._last_exit: int | None = None
        # a crash's backoff: the game starts again at this monotonic time unless something else happens first
        self._restart_at: float | None = None
        self._crashes = 0

        self._control = control.ControlDaemon(popen_fn=control_popen_fn, probe_fn=control_probe_fn, run_fn=self.run_fn)
        self._control_error: str | None = None
        self._query_port: int | None = None
        # while a socket update runs, a new kilnctl does not restart the daemon (it waits for the answer); after the
        # answer, the restart is due at this monotonic time
        self._defer_control_restart = False
        self._control_restart_waits = False
        self._control_restart_due: float | None = None
        # the last `mods_sync` that failed: (the mods folder's signature then, the error), so the list's next reads of
        # an unchanged folder do not run (and log) the same failing sync again
        self._mods_sync_failed: tuple[str, str] | None = None

    def _parse_optional_cron(self, env_name: str, default: str) -> CronSchedule | None:
        raw = env_str(env_name, default, self.environ).strip()
        if not raw or raw.lower() in ("off", "none", "false", "disabled"):
            return None
        return CronSchedule.parse(raw)

    def ensure_layout(self) -> None:
        for key in ("root", "server", "mods", "config", "backups", "prefix", "state"):
            self.dirs[key].mkdir(parents=True, exist_ok=True)
        for sub, env_key in (
            ("config", "XDG_CONFIG_HOME"),
            ("data", "XDG_DATA_HOME"),
            ("cache", "XDG_CACHE_HOME"),
            ("state", "XDG_STATE_HOME"),
        ):
            p = self.dirs["state"] / "xdg" / sub
            p.mkdir(parents=True, exist_ok=True)
            self.environ.setdefault(env_key, str(p))

    def acquire_maintenance(self, reason: str) -> None:
        write_json_atomic(
            self.dirs["state"] / "maintenance.lock",
            {"reason": reason, "pid": os.getpid(), "startedAt": now_utc_iso()},
        )

    def release_maintenance(self) -> None:
        try:
            (self.dirs["state"] / "maintenance.lock").unlink(missing_ok=True)
        except OSError:
            pass

    # -- the hold and manager-state.json ---------------------------------------------------------------------

    def read_held(self) -> dict[str, Any] | None:
        """`/data/state/held.json` (`{by, at}`): a stop that keeps the server down, also across a container restart."""
        try:
            doc = read_json_optional(self.dirs["state"] / HELD_FILE)
        except (OSError, ValueError):
            return {"by": None, "at": None}  # unreadable: still a hold (a customer's Stop means stopped)
        if doc is None:
            return None
        return doc if isinstance(doc, dict) else {"by": None, "at": None}

    def set_held(self, by: str) -> None:
        write_json_atomic(self.dirs["state"] / HELD_FILE, {"by": by, "at": now_utc_iso()}, mode=0o600)
        self._publish()

    def clear_held(self) -> None:
        try:
            (self.dirs["state"] / HELD_FILE).unlink(missing_ok=True)
        except OSError as exc:
            log_warn(f"Could not clear the hold ({exc})")
        self._publish()

    def _publish(self) -> None:
        """Writes manager-state.json when anything in it changed: `{state, since, held, heldBy, task, stage, message,
        lastExit}`; `state` is running, stopped, held, starting, stopping or updating (control::proto::HostState)."""
        held = self.read_held()
        if self._phase is not None:
            state = self._phase
        elif self.is_running():
            state = "running"
        elif held is not None:
            state = "held"
        else:
            state = "stopped"
        with self._state_lock:
            prev = self._state_doc
            doc = {
                "state": state,
                "since": prev.get("since") if prev.get("state") == state else now_utc_iso(),
                "held": held is not None,
                "heldBy": held.get("by") if held is not None else None,
                "task": self._task,
                "stage": self._stage,
                "message": self._message,
                "lastExit": self._last_exit,
            }
            if doc == prev:
                return
            self._state_doc = doc
        try:
            write_json_atomic(self.dirs["state"] / STATE_FILE, doc)
        except OSError as exc:
            log_warn(f"Could not write {STATE_FILE}: {exc}")

    def state_snapshot(self) -> dict[str, Any]:
        with self._state_lock:
            return dict(self._state_doc)

    @contextmanager
    def _phase_ctx(self, phase: str) -> Iterator[None]:
        prev = self._phase
        self._phase = phase
        self._publish()
        try:
            yield
        finally:
            self._phase = prev
            self._publish()

    @contextmanager
    def _task_ctx(self, task: str, stage: str | None = None, message: str | None = None) -> Iterator[None]:
        prev = (self._task, self._stage, self._message)
        self._task, self._stage, self._message = task, stage, message
        self._publish()
        try:
            yield
        finally:
            self._task, self._stage, self._message = prev
            self._publish()

    def _set_stage(self, stage: str | None, message: str | None = None) -> None:
        self._stage, self._message = stage, message
        self._publish()

    # -- the control port's daemon ----------------------------------------------------------------------------

    def _control_sync(self, query_port: int | None = None, wait: bool = True) -> None:
        """Starts, restarts or stops the daemon to match KILN_CONTROL, the query port and kilnctl."""
        if query_port is not None:
            self._query_port = query_port
        if self._query_port is None:
            return
        settings: control.ControlSettings | None = None
        try:
            if control.control_enabled(self.environ):
                settings = control.resolve_settings({**self.environ, **self._control_secrets}, self._query_port, self.dirs["state"])
            error = None
        except ValueError as exc:
            error = str(exc)
        if error is not None and error != self._control_error:
            log_error(f"Control port: {error}. It stays closed until this is fixed")
        self._control_error = error
        kilnctl = resolve_kilnctl_bin(self.dirs["state"])
        if self._control.ensure(settings, kilnctl, self.environ, wait=wait, defer_kilnctl_restart=self._defer_control_restart):
            self._control_restart_waits = True

    def _tick_control_restart(self) -> None:
        """The daemon's restart on a new kilnctl that waited for a socket update's answer (`_drain_commands`)."""
        if self._control_restart_due is not None and time.monotonic() >= self._control_restart_due:
            self._control_restart_due = None
            self._control_sync(wait=True)

    def _control_settings(self) -> control.ControlSettings | None:
        return self._control.settings

    # -- the game ---------------------------------------------------------------------------------------------

    def _poll_proc(self) -> int | None:
        if self.proc is None:
            return None
        if self._reaped_proc_rc is not None:
            rc = self._reaped_proc_rc
            self._reaped_proc_rc = None
            return rc
        return self.proc.poll()

    def is_running(self) -> bool:
        return self.proc is not None and self._reaped_proc_rc is None and self.proc.poll() is None

    def request_stop(self) -> None:
        self._stop_event.set()
        with self._wake_cond:
            self._wake_cond.notify_all()

    def stop_server(self) -> None:
        if not self.is_running():
            self.proc = None
            return
        with self._phase_ctx("stopping"):
            self._stop_server()

    def _stop_server(self) -> None:
        kilnctl = resolve_kilnctl_bin(self.dirs["state"])
        stop_timeout = env_int("STOP_TIMEOUT", 90, self.environ, minimum=10, maximum=900)
        log_info(f"Stopping Enshrouded server cleanly via `{kilnctl} stop {self.instance}`...")
        try:
            res = self.run_fn(
                [kilnctl, "stop", self.instance],
                env=self.environ,
                capture_output=True,
                text=True,
                timeout=stop_timeout + 15,
                check=False,
            )
            if res.returncode != 0:
                detail = (res.stderr or res.stdout or "").strip()
                log_warn(f"kilnctl stop exited {res.returncode}: {detail}")
        except (OSError, subprocess.TimeoutExpired) as exc:
            log_warn(f"kilnctl stop failed: {exc}")

        assert self.proc is not None
        deadline = time.monotonic() + max(15, stop_timeout)
        rc = self._poll_proc()
        while rc is None and time.monotonic() < deadline:
            time.sleep(0.2)
            rc = self._poll_proc()

        if rc is None and self._reaped_proc_rc is None and self.proc.poll() is None:
            log_warn("kilnctl run supervisor still alive after stop; sending SIGTERM")
            try:
                self.proc.terminate()
                self.proc.wait(timeout=15)
            except Exception:
                log_warn("Forcing SIGKILL on lingering server process")
                try:
                    self.proc.kill()
                    self.proc.wait(timeout=5)
                except Exception:
                    pass
        if rc is None:
            rc = getattr(self.proc, "returncode", None)
        if isinstance(rc, int):
            self._last_exit = rc
        self._reaped_proc_rc = None
        self.proc = None

    def _protected_dests(self) -> set[str]:
        rel = kilnwarden_unit(self.dirs["state"])
        return {rel} if rel else set()

    def sync_all(self, skip_modpack: bool = False) -> int:
        server_dir = self.dirs["server"]
        mods_dir = self.dirs["mods"]
        config_dir = self.dirs["config"]
        state_dir = self.dirs["state"]
        kilnctl = resolve_kilnctl_bin(state_dir)

        cfg = sync_enshrouded_server_json(server_dir, config_dir, state_dir, self.environ)
        query_port = int(cfg["queryPort"])
        write_kilnctl_instance(query_port=query_port, environ=self.environ)

        kw_info = sync_kilnwarden(server_dir, state_dir, query_port=query_port, environ=self.environ)
        protected: set[str] = set()
        if kw_info.get("managedModRel"):
            protected.add(str(kw_info["managedModRel"]))

        if not skip_modpack:
            sync_modpack(server_dir, state_dir, kilnctl_bin=kilnctl, environ=self.environ, runner=self.run_fn)

        sync_mods_directory(server_dir, mods_dir, state_dir, protected_dests=protected)
        sync_config_directory(server_dir, config_dir, state_dir)
        return query_port

    def run_backup(self, reason: str) -> dict[str, Any] | None:
        if not env_bool("BACKUP_ENABLED", True, self.environ) and reason == "scheduled":
            return None
        keep = env_int("BACKUP_KEEP", env_int("BACKUP_MAX_COUNT", 20, self.environ), self.environ, minimum=0)
        comp = env_str("BACKUP_COMPRESSION", "zstd", self.environ)
        return self.backup_fn(
            self.dirs["server"],
            self.dirs["prefix"],
            self.dirs["backups"],
            reason=reason,
            compression=comp,
            keep=keep,
        )

    def start_server(self) -> None:
        if self.is_running():
            return
        with self._phase_ctx("starting"):
            self._start_server()

    def _start_server(self) -> None:
        self._restart_at = None
        self.ensure_layout()
        self.ensure_prefix_fn(self.dirs["prefix"], self.environ)
        query_port = self.sync_all()
        # the daemon holds its port before the game starts (an older Kiln.Admin would take the query port number)
        self._control_sync(query_port, wait=True)

        kilnctl = resolve_kilnctl_bin(self.dirs["state"])
        if env_bool("PREFLIGHT_ON_START", True, self.environ):
            self.preflight_fn(kilnctl, self.instance, self.environ)

        launch_env = control.game_env(self.environ, self._control_settings())
        launch_env["INVOCATION_ID"] = secrets.token_hex(16)
        launch_env.pop("SYSTEMD_EXEC_PID", None)

        log_info(f"Starting Enshrouded server via `{kilnctl} run {self.instance}`...")
        self._reaped_proc_rc = None
        self.proc = self.popen_fn([kilnctl, "run", self.instance], env=launch_env)

    def run_update_cycle(self, dry_run: bool = False, reason: str = "update", repair_only: bool = False) -> Any:
        """One update (apply_coordinated_update); `repair_only`: installs a half-installed Kiln again, nothing else."""
        self.acquire_maintenance(reason)
        try:
            with self._task_ctx("update", "check"), self._phase_ctx("updating"):
                res = self.update_fn(
                    environ=self.environ,
                    stop_server_cb=self.stop_server,
                    is_running_cb=self.is_running,
                    start_server_cb=self._start_after_update,
                    dry_run=dry_run,
                    stage_cb=self._set_stage,
                    **({"repair_only": True} if repair_only else {}),
                )
            self._last_update_check_mono = time.monotonic()
            return res
        finally:
            self.release_maintenance()
            # an update that replaced kilnctl restarts the daemon (also when the game was down); waiting prints the
            # banner, which a daemon that first comes up now (the old kilnctl had no control port) has not shown yet
            self._control_sync(wait=True)

    def _start_after_update(self) -> None:
        """An update starts the server it stopped again (also when the update failed), unless the container is stopping
        meanwhile, or a hold came in (`_start_unless_held`)."""
        if self._stop_event.is_set():
            log_info("The container is stopping: the server is not started again after the update")
            return
        self._start_unless_held()

    def restore(self, name: str, by: str) -> dict[str, Any]:
        """`restore {name, by}`: a safety backup, stop, restore, start (unless the server is held)."""
        if not isinstance(name, str) or "/" in name or not BACKUP_NAME_RE.fullmatch(name):
            return {"ok": False, "why": "invalid", "error": f"not one of the image's backups: {name!r}"}
        archive = self.dirs["backups"] / name
        if not archive.is_file() or archive.is_symlink():
            return {"ok": False, "why": "not-found", "error": f"backups/{name}: not found"}
        log_info(f"Restore of {name} asked by {by}")
        keep = env_int("BACKUP_KEEP", env_int("BACKUP_MAX_COUNT", 20, self.environ), self.environ, minimum=0)
        comp = env_str("BACKUP_COMPRESSION", "zstd", self.environ)
        self.acquire_maintenance("restore")
        safety: dict[str, Any] | None = None
        try:
            with self._task_ctx("restore", "backup", f"safety backup before restoring {name}"):
                # keep=0: no pruning yet, so the backup being restored cannot be pruned away by its own safety copy
                safety = self.backup_fn(
                    self.dirs["server"], self.dirs["prefix"], self.dirs["backups"],
                    reason="pre-restore", compression=comp, keep=0,
                )
                was_running = self.is_running()
                self._set_stage("stop")
                self.stop_server()
                self._set_stage("restore", f"restoring {name}")
                error: str | None = None
                try:
                    self.restore_fn(archive, self.dirs["server"], self.dirs["prefix"], server_running_check=self.is_running)
                except Exception as exc:
                    error = str(exc)
                    log_error(f"Restore of {name} failed: {exc}")
                started = False
                if self.read_held() is None:
                    self._set_stage("start")
                    self.start_server()
                    started = True
                elif was_running:
                    log_info("The server is held; it stays stopped after the restore (Start clears the hold)")
                if keep > 0:
                    prune_backups(self.dirs["backups"], keep=keep)
        finally:
            self.release_maintenance()
        out: dict[str, Any] = {
            "ok": error is None,
            "restored": name if error is None else None,
            "safety": (safety or {}).get("archive"),
            "started": started,
        }
        if error is not None:
            out["error"] = f"restore failed: {error}" + (f"; the safety backup is {out['safety']}" if out["safety"] else "")
        return out

    def mods_change(self, req: dict[str, Any], by: str) -> dict[str, Any]:
        log_info(f"Mods change {req.get('action')!r} asked by {by}")
        server_dir, mods_dir, state_dir = self.dirs["server"], self.dirs["mods"], self.dirs["state"]
        with self._task_ctx("mods_change", str(req.get("action") or "")):
            return change_mods(
                server_dir,
                mods_dir,
                state_dir,
                req,
                sync_fn=lambda: sync_mods_directory(server_dir, mods_dir, state_dir, protected_dests=self._protected_dests(), running=self.is_running()),
                uploads_dir=state_dir / control.STATE_SUBDIR / "uploads",
                save_dir=resolve_save_dir(server_dir, self.dirs["prefix"]),
                environ=self.environ,
            )

    def mods_sync(self) -> dict[str, Any]:
        """`mods_sync`: the mods sync, when /data/mods changed since the last one (a hand change while the server
        runs). The control port asks before it lists the mods; when nothing changed nothing is read but names and
        sizes, nothing is written. `{ok, changed, synced, removed, skipped, leftOut}`. A sync that failed (a link in
        /data/mods, a name the sync refuses) is not run again until the folder changes: `{ok: false, error}` meanwhile,
        without a new line in the log."""
        server_dir, mods_dir, state_dir = self.dirs["server"], self.dirs["mods"], self.dirs["state"]
        protected = self._protected_dests()
        if mods_in_sync(server_dir, mods_dir, state_dir, protected, running=self.is_running()):
            self._mods_sync_failed = None
            return {"ok": True, "changed": False, "synced": [], "removed": [], "skipped": [], "leftOut": []}
        sig = mods_signature(mods_dir, protected)
        if self._mods_sync_failed is not None and self._mods_sync_failed[0] == sig:
            return {"ok": False, "changed": False, "error": self._mods_sync_failed[1]}
        log_info("The mods folder changed since the last sync: syncing it")
        try:
            with self._task_ctx("mods_sync"):
                res = sync_mods_directory(server_dir, mods_dir, state_dir, protected_dests=protected, running=self.is_running())
        except Exception as exc:
            self._mods_sync_failed = (sig, str(exc))
            raise
        self._mods_sync_failed = None
        return {"ok": True, "changed": True, **res}

    # -- the manager socket -----------------------------------------------------------------------------------

    def _socket_request(self, req: dict[str, Any]) -> dict[str, Any]:
        cmd = str(req.get("cmd") or "").strip().lower()
        if cmd in FAST_COMMANDS:
            try:
                return self._handle_fast_request(cmd, req)
            except ValueError as exc:  # a path the jail rules refuse (`..`, absolute, ...)
                return {"ok": False, "why": "invalid", "error": str(exc)}
        return self._enqueue_socket_request(req)

    def _handle_fast_request(self, cmd: str, req: dict[str, Any]) -> dict[str, Any]:
        d = self.dirs
        if cmd == "state":
            return {"ok": True, **self.state_snapshot()}
        if cmd == "mods_owner":
            return {"ok": True, **mod_owner(d["server"], d["mods"], d["state"], str(req.get("dest") or ""), self.environ)}
        if cmd == "config_owner":
            return {"ok": True, **config_owner(d["server"], d["config"], d["state"], str(req.get("file") or ""), self.environ)}
        return {"ok": True, **settings_locks(d["server"], self.environ)}

    def _enqueue_socket_request(self, req: dict[str, Any]) -> dict[str, Any]:
        done = threading.Event()
        box: dict[str, Any] = {}
        self._cmd_queue.put((req, done, box))
        with self._wake_cond:
            self._wake_cond.notify_all()
        if not done.wait(timeout=SOCKET_WAIT_S):
            return {"ok": False, "why": "busy", "error": "timed out waiting for manager"}
        return box

    @staticmethod
    def _by(req: dict[str, Any]) -> str:
        raw = req.get("by")
        text = "".join(ch for ch in str(raw) if ch.isprintable()).strip()[:MAX_BY_CHARS] if raw is not None else ""
        return text or "manager socket"

    def _handle_control_request(self, req: dict[str, Any]) -> dict[str, Any]:
        cmd = str(req.get("cmd") or "").strip().lower()
        by = self._by(req)
        if cmd == "status":
            return {
                "ok": True,
                "running": self.is_running(),
                "pid": getattr(self.proc, "pid", None) if self.is_running() else None,
                "instance": self.instance,
            }
        if cmd in FAST_COMMANDS:
            return self._handle_fast_request(cmd, req)
        if cmd == "sync":
            with self._task_ctx("sync"):
                self.sync_all(skip_modpack=bool(req.get("skipModpack", False)))
            return {"ok": True, "message": "Synced configs, mods, and Kilnwarden settings"}
        if cmd == "backup":
            reason = str(req.get("reason") or "manual")
            if "by" in req:
                log_info(f"Backup ({reason}) asked by {by}")
            with self._task_ctx("backup", "backup"):
                res = self.run_backup(reason=reason)
            return {"ok": True, "backup": res}
        if cmd == "update":
            dry = bool(req.get("dryRun", False))
            if "by" in req:
                log_info(f"Update{' check' if dry else ''} asked by {by}")
            # the control port's daemon asks and waits for this answer: a new kilnctl restarts it after the answer
            # (_drain_commands), never under it, or the update's task would go with the old daemon
            self._defer_control_restart = True
            try:
                plan = self.run_update_cycle(dry_run=dry)
            finally:
                self._defer_control_restart = False
            return {
                "ok": True,
                "action": getattr(plan, "game_update_action", None),
                "localGameBuild": getattr(plan, "local_game_build", None),
                "remoteGameBuild": getattr(plan, "remote_game_build", None),
                "installedKilnVersion": getattr(plan, "installed_kiln_version", None),
                "targetKilnVersion": getattr(plan, "target_kiln_version", None),
                "notes": getattr(plan, "notes", []),
            }
        if cmd == "restart":
            self._restart_at = None
            if self.read_held() is not None:
                log_info(f"Restart asked by {by}: the hold is cleared")
                self.clear_held()
            with self._task_ctx("restart"):
                if self.is_running():
                    self.stop_server()
                self.start_server()
            return {"ok": True, "message": "Server restarted"}
        if cmd == "start":
            self._restart_at = None
            held = self.read_held()
            if held is not None:
                log_info(f"Start asked by {by}: the hold (by {held.get('by')}) is cleared")
                self.clear_held()
            if self.is_running():
                return {"ok": True, "message": "The server is running already", "state": self.state_snapshot()}
            log_info(f"Starting the server (asked by {by})")
            with self._task_ctx("start"):
                self.start_server()
            return {"ok": True, "message": "Server started", "state": self.state_snapshot()}
        if cmd == "stop":
            hold = req.get("hold", True)
            if not isinstance(hold, bool):
                return {"ok": False, "why": "invalid", "error": "hold must be true or false"}
            self._restart_at = None
            if hold:
                # written before the stop: a manager that dies half way still comes back held
                self.set_held(by)
            log_info(f"Stop asked by {by}" + ("; the server stays stopped until it is started (kiln-cmd start, or Start in the launcher)" if hold else ""))
            if self.is_running():
                with self._task_ctx("stop"):
                    self.stop_server()
            return {"ok": True, "held": hold, "message": "Server stopped", "state": self.state_snapshot()}
        if cmd == "restore":
            return self.restore(str(req.get("name") or ""), by)
        if cmd == "mods_change":
            return self.mods_change(req, by)
        if cmd == "mods_sync":
            return self.mods_sync()
        # the daemon reads "unknown command" as an image older than its commands: keep the words
        return {"ok": False, "why": "invalid", "error": f"unknown command {cmd!r}"}

    def _drain_commands(self) -> None:
        while True:
            try:
                req, done, box = self._cmd_queue.get_nowait()
            except queue.Empty:
                break
            try:
                resp = self._handle_control_request(req)
                box.update(resp)
            except Exception as exc:
                # the asker gets the error; the log keeps it too (an update that restarts the control port's daemon
                # leaves no one to read the answer)
                cmd = req.get("cmd") if isinstance(req, dict) else None
                log_error(f"{cmd if isinstance(cmd, str) and cmd.isidentifier() else 'A request'} over the manager socket failed: {exc}")
                box.update({"ok": False, "error": str(exc)})
            finally:
                done.set()
                if self._control_restart_waits:
                    # the asker has its answer: its daemon restarts on the new kilnctl a moment later
                    self._control_restart_waits = False
                    self._control_restart_due = time.monotonic() + CONTROL_RESTART_GRACE_S

    def _tick_schedule(self) -> None:
        now = self.now_fn()
        if now.tzinfo is None:
            now = now.replace(tzinfo=timezone.utc)
        minute_key = (now.year, now.month, now.day, now.hour, now.minute)
        if minute_key != self._last_cron_minute:
            self._last_cron_minute = minute_key
            if self._backup_cron is not None and env_bool("BACKUP_ENABLED", True, self.environ):
                if self._backup_cron.matches(now):
                    log_info("Scheduled backup triggered by BACKUP_CRON")
                    try:
                        with self._task_ctx("backup", "backup"):
                            self.run_backup(reason="scheduled")
                    except Exception as exc:
                        log_error(f"Scheduled backup failed: {exc}")
            if self._update_cron is not None and self._update_cron.matches(now):
                log_info("Scheduled update check triggered by UPDATE_CRON")
                try:
                    self.run_update_cycle()
                except Exception as exc:
                    log_error(f"Scheduled update check failed: {exc}")

        if self._update_interval_min > 0:
            elapsed = time.monotonic() - self._last_update_check_mono
            if elapsed >= self._update_interval_min * 60:
                log_info("Periodic update check triggered by UPDATE_CHECK_INTERVAL_MIN")
                try:
                    self.run_update_cycle()
                except Exception as exc:
                    log_error(f"Periodic update check failed: {exc}")
                    self._last_update_check_mono = time.monotonic()

    def _has_backup_sources(self) -> bool:
        return (
            resolve_save_dir(self.dirs["server"], self.dirs["prefix"]).is_dir()
            or (self.dirs["server"] / "kiln" / "data").is_dir()
        )

    def _bootstrap_config(self) -> int:
        self.ensure_layout()
        retire_stale_staged_kilnctl(self.dirs["state"], self.environ)
        cfg = sync_enshrouded_server_json(
            self.dirs["server"], self.dirs["config"], self.dirs["state"], self.environ
        )
        query_port = int(cfg["queryPort"])
        write_kilnctl_instance(query_port=query_port, environ=self.environ)
        return query_port

    def _bootstrap_update(self) -> None:
        has_game = (self.dirs["server"] / "enshrouded_server.exe").is_file()
        if env_bool("UPDATE_ON_START", True, self.environ) or not has_game:
            self.run_update_cycle(reason="initial-update")
        elif kiln_half_installed(self.dirs["server"]):
            # no update at the start, but `kilnctl run` refuses a Kiln an install left half installed (the container
            # halted at every start): installed again at the version it had, from the bundles at hand
            log_warn(
                "Kiln is only partly installed in the server folder (an install stopped before it finished, or the "
                "container stopped while it ran): installing it again at its own version (UPDATE_ON_START=false: "
                "nothing is updated)"
            )
            self.run_update_cycle(reason="repair-kiln", repair_only=True)
        warn_if_image_outdated(installed_version=read_installed_kiln_version(self.dirs["server"]))
        if env_bool("BACKUP_ON_START", False, self.environ) and self._has_backup_sources():
            self.acquire_maintenance("initial-backup")
            try:
                with self._task_ctx("backup", "backup"):
                    self.run_backup(reason="startup")
            finally:
                self.release_maintenance()

    def _bootstrap_initial(self) -> None:
        self._bootstrap_config()
        self._bootstrap_update()

    def _reap_hooks(self) -> dict[int, Callable[[int], None]]:
        return self._control.reap_hooks()

    def _start_unless_held(self) -> None:
        held = self.read_held()
        if held is None:
            self.start_server()
            return
        log_warn(
            f"The server is held stopped (by {held.get('by') or 'unknown'} at {held.get('at') or '?'}); it is not started. "
            "Start it with `kiln-cmd start`, or Start in the Kiln Launcher"
        )
        self._publish()

    def run_forever(self) -> int:
        self.ensure_layout()
        set_log_file(self.dirs["state"] / LOG_FILE)
        self._publish()
        if self.enable_socket:
            sock_path = self.dirs["state"] / "manager.sock"
            self._sock_server = _ControlSocketServer(sock_path, self._socket_request)
            self._sock_server.start_listening()

        exit_code = 0
        auto_restart = env_bool("AUTO_RESTART", True, self.environ)
        restart_on_zero = env_bool("RESTART_ON_EXIT", True, self.environ)
        max_crashes = env_int("MAX_CRASH_RESTARTS", 10, self.environ, minimum=0)

        try:
            # the daemon first: it answers (state, logs, updating) while the initial update runs
            self._control_sync(self._bootstrap_config(), wait=True)
            self._bootstrap_update()
            # commands that came in during the initial update first: a Stop holds before the game starts
            self._drain_commands()
            self._start_unless_held()

            while not self._stop_event.is_set():
                self._drain_commands()
                self._tick_control_restart()
                self._tick_schedule()
                self._control.poll()

                if self.proc is not None:
                    rc = self._poll_proc()
                    reaped_rc = _reap_zombies(getattr(self.proc, "pid", None) if rc is None else None, self._reap_hooks())
                    if rc is None and reaped_rc is not None:
                        rc = reaped_rc
                    if rc is not None:
                        self.proc = None
                        self._reaped_proc_rc = None
                        self._last_exit = rc
                        self._publish()
                        if self._stop_event.is_set():
                            break
                        if rc == RESTART_EXIT_CODE:
                            log_info("Server exited with restart request (75); syncing and starting cleanly")
                            self._crashes = 0
                            self._start_unless_held()
                            continue
                        if rc in REFUSAL_EXIT_CODES:
                            log_error(
                                f"kilnctl run exited {rc} (startup policy refusal); halting container instead of loop-restarting"
                            )
                            exit_code = rc
                            break
                        if rc == 0:
                            if restart_on_zero:
                                log_info("Server exited 0 cleanly; restarting because RESTART_ON_EXIT=true")
                                self._crashes = 0
                                self._start_unless_held()
                                continue
                            log_info("Server exited 0; shutting down cleanly")
                            exit_code = 0
                            break

                        self._crashes += 1
                        if not auto_restart:
                            log_error(f"Server exited unexpectedly with code {rc} (AUTO_RESTART=false)")
                            exit_code = rc if rc != 0 else 1
                            break
                        if max_crashes > 0 and self._crashes > max_crashes:
                            log_error(f"Exceeded MAX_CRASH_RESTARTS={max_crashes}; exiting with code {rc}")
                            exit_code = rc if rc != 0 else 1
                            break
                        backoff = min(60, 5 * (2 ** (self._crashes - 1)))
                        log_warn(f"Server exited unexpectedly with code {rc}; restarting in {backoff}s (attempt {self._crashes})")
                        # the loop keeps answering commands meanwhile: a Stop now holds it, a Start starts it at once
                        self._restart_at = time.monotonic() + backoff
                        self._message = f"restarting in {backoff} s after exit code {rc}"
                        self._publish()
                        continue
                else:
                    _reap_zombies(None, self._reap_hooks())
                    if self._restart_at is not None and time.monotonic() >= self._restart_at:
                        self._restart_at = None
                        self._message = None
                        if self.read_held() is None:
                            self.start_server()
                        else:
                            self._publish()
                        continue

                with self._wake_cond:
                    self._wake_cond.wait(timeout=0.5)

            if self._stop_event.is_set():
                self.acquire_maintenance("shutdown")
                try:
                    self.stop_server()
                    if env_bool("BACKUP_ON_STOP", True, self.environ) and self._has_backup_sources():
                        log_info("Creating shutdown backup (BACKUP_ON_STOP=true)...")
                        try:
                            self.run_backup(reason="shutdown")
                        except Exception as exc:
                            log_warn(f"Shutdown backup failed: {exc}")
                finally:
                    self.release_maintenance()
                exit_code = 0
        finally:
            # after the game: the daemon answers (stopping) until the end
            self._control.stop()
            if self._sock_server is not None:
                self._sock_server.stop_listening()
            set_log_file(None)
        return exit_code


def send_socket_command(
    req: dict[str, Any],
    environ: dict[str, str] | None = None,
    timeout: float = 600.0,
) -> dict[str, Any] | None:
    env = os.environ if environ is None else environ
    sock_path = data_dirs(env)["state"] / "manager.sock"
    if not sock_path.is_socket():
        return None
    cli = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
    cli.settimeout(timeout)
    try:
        cli.connect(str(sock_path))
        cli.sendall((json.dumps(req) + "\n").encode("utf-8"))
        buf = b""
        while b"\n" not in buf and len(buf) < 1024 * 1024:
            chunk = cli.recv(4096)
            if not chunk:
                break
            buf += chunk
        if not buf:
            return {"ok": False, "error": "empty response from manager"}
        return json.loads(buf.decode("utf-8").strip())
    except (FileNotFoundError, ConnectionRefusedError, ConnectionResetError):
        return None
    finally:
        cli.close()


def cli_main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(prog="kiln-manager", description="Kiln Docker server manager")
    sub = parser.add_subparsers(dest="command")

    up_p = sub.add_parser("update", help="Run coordinated Kiln + SteamCMD update check")
    up_p.add_argument("--dry-run", action="store_true")
    up_p.add_argument("--offline", action="store_true", help="Bypass live manager socket")

    sync_p = sub.add_parser("sync", help="Sync mods, configs, and Kilnwarden state")
    sync_p.add_argument("--skip-modpack", action="store_true")

    bk_p = sub.add_parser("backup", help="Create or inspect backups")
    bk_p.add_argument("--offline", action="store_true", help="Bypass live manager socket")
    bk_p.add_argument("--list", dest="list_flag", action="store_true", help="List backups")
    bk_p.add_argument("--restore", dest="restore_flag", action="store_true", help="Restore a backup")
    bk_p.add_argument("extra", nargs=argparse.REMAINDER)

    cmd_p = sub.add_parser("cmd", help="Control server (status|state|start|stop|restart|preflight)")
    cmd_p.add_argument("action", choices=("status", "state", "start", "stop", "restart", "preflight"))

    args = parser.parse_args(argv)
    if args.command is None:
        mgr = ServerManager()

        def _on_signal(signum: int, _frame: Any) -> None:
            log_info(f"Received signal {signum}; initiating graceful shutdown...")
            mgr.request_stop()

        signal.signal(signal.SIGTERM, _on_signal)
        signal.signal(signal.SIGINT, _on_signal)
        return mgr.run_forever()

    env = dict(os.environ)
    dirs = data_dirs(env)

    if args.command == "update":
        if not args.offline:
            resp = send_socket_command({"cmd": "update", "dryRun": args.dry_run})
            if resp is not None:
                print(json.dumps(resp, indent=2))
                return 0 if resp.get("ok") else 1
        plan = apply_coordinated_update(environ=env, dry_run=args.dry_run)
        print(
            json.dumps(
                {
                    "ok": True,
                    "action": plan.game_update_action,
                    "localGameBuild": plan.local_game_build,
                    "remoteGameBuild": plan.remote_game_build,
                    "installedKilnVersion": plan.installed_kiln_version,
                    "targetKilnVersion": plan.target_kiln_version,
                    "notes": plan.notes,
                },
                indent=2,
            )
        )
        return 0

    if args.command == "sync":
        resp = send_socket_command({"cmd": "sync", "skipModpack": args.skip_modpack})
        if resp is not None:
            print(json.dumps(resp, indent=2))
            return 0 if resp.get("ok") else 1
        mgr = ServerManager(environ=env, enable_socket=False)
        mgr.ensure_layout()
        mgr.sync_all(skip_modpack=args.skip_modpack)
        return 0

    if args.command == "backup":
        raw_extra = list(args.extra or [])
        normalized: list[str] = []
        offline = bool(args.offline)
        if args.list_flag:
            normalized.append("list")
        if args.restore_flag:
            normalized.append("restore")
        for item in raw_extra:
            if item == "--offline":
                offline = True
            elif item == "--list":
                normalized.append("list")
            elif item == "--restore":
                normalized.append("restore")
            else:
                normalized.append(item)
        if not offline and (not normalized or normalized[0] == "create"):
            reason = "manual"
            if len(normalized) > 1:
                if normalized[1] == "--reason" and len(normalized) > 2:
                    reason = normalized[2]
                elif normalized[1].startswith("--reason="):
                    reason = normalized[1].split("=", 1)[1] or "manual"
                else:
                    reason = normalized[1]
            resp = send_socket_command({"cmd": "backup", "reason": reason})
            if resp is not None:
                print(json.dumps(resp, indent=2))
                return 0 if resp.get("ok") else 1
        return backup_main(normalized)

    if args.command == "cmd":
        inst = get_instance_name(env)
        kilnctl = resolve_kilnctl_bin(dirs["state"])
        if args.action in ("status", "preflight"):
            res = subprocess.run([kilnctl, args.action, inst], env=control.without_secrets(env), check=False)
            return res.returncode
        if args.action == "stop":
            # through the manager, which keeps it stopped (held) until `kiln-cmd start`; a bare `kilnctl stop` would be
            # started again at once (RESTART_ON_EXIT)
            resp = send_socket_command({"cmd": "stop", "by": "kiln-cmd", "hold": True})
            if resp is None:
                log_warn("Manager socket unavailable; stopping with kilnctl directly")
                res = subprocess.run([kilnctl, "stop", inst], env=control.without_secrets(env), check=False)
                return res.returncode
            print(json.dumps(resp, indent=2))
            return 0 if resp.get("ok") else 1
        if args.action in ("start", "restart", "state"):
            req: dict[str, Any] = {"cmd": args.action}
            if args.action != "state":
                req["by"] = "kiln-cmd"
            resp = send_socket_command(req)
            if resp is None:
                log_error("Manager socket unavailable; container manager is not running")
                return 1
            print(json.dumps(resp, indent=2))
            return 0 if resp.get("ok") else 1

    return 2


if __name__ == "__main__":
    raise SystemExit(cli_main())
