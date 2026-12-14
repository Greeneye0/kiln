# SPDX-License-Identifier: MIT
"""The control port (docs/kiln/launcher/control-port.md section 8): its environment, the daemon child
(`kilnctl control serve --host docker`), the start banner, and the loopback health probe.

The daemon owns the port and its state (`/data/state/control/`: logins, the TLS key, the audit log, uploads). The
manager starts it before the game, restarts it with a backoff when it dies or when an update replaced kilnctl, and
stops it after the game on shutdown. Nothing here logs a password to a file: a generated one goes to the container's
own output once (`console_only`), and stays readable in `/data/state/control-password.txt` (0600, the daemon's file).
"""

from __future__ import annotations

import base64
import hashlib
import http.client
import ipaddress
import json
import os
import socket
import ssl
import subprocess
import time
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any, Callable

from .common import console_only, env_bool, env_int, env_str, log_error, log_info, log_warn

PROTO = "kiln-control/1"
DEFAULT_BIND = "0.0.0.0"
STATE_SUBDIR = "control"
PASSWORD_FILE = "control-password.txt"
OWNER_LOGIN = "owner"  # control::auth_store::OWNER
PASSWORD_MIN_CHARS = 12  # control::proto::PASSWORD_MIN_CHARS
SECRET_VARS = ("KILN_CONTROL_PASSWORD", "KILN_CONTROL_PASSWORD_FILE")
CONTROL_VARS = (
    "KILN_CONTROL",
    "KILN_CONTROL_PORT",
    "KILN_CONTROL_BIND",
    "KILN_CONTROL_PASSWORD",
    "KILN_CONTROL_PASSWORD_FILE",
    "KILN_CONTROL_TLS_CERT",
    "KILN_CONTROL_TLS_KEY",
    "KILN_CONTROL_PROXY_FROM",
)

READY_TIMEOUT_S = 10.0
BACKOFF_MIN_S = 1.0
BACKOFF_MAX_S = 60.0
STABLE_AFTER_S = 60.0
STOP_TIMEOUT_S = 10.0
PROBE_MAX_BODY = 64 * 1024


# ---------------------------------------------------------------------------------------------------------------
# Environment


def without_secrets(environ: dict[str, str]) -> dict[str, str]:
    """An environment for a child that is not the daemon (kilnctl, steamcmd, wine, the game): no control password."""
    return {k: v for k, v in environ.items() if k not in SECRET_VARS}


def control_enabled(environ: dict[str, str] | None = None) -> bool:
    """`KILN_CONTROL`: `on` starts the daemon; unset, empty or `off` leaves the port closed (the default)."""
    raw = env_str("KILN_CONTROL", "off", environ).strip().lower()
    if raw in ("", "off", "false", "0", "no"):
        return False
    if raw in ("on", "true", "1", "yes"):
        return True
    raise ValueError(f"KILN_CONTROL must be on or off, got {raw!r}")


@dataclass(frozen=True)
class ControlSettings:
    port: int
    bind: str
    state_dir: Path
    password_file: Path
    # The owner login's password from KILN_CONTROL_PASSWORD(_FILE); never printed (repr) and never logged.
    password: str | None = field(default=None, repr=False)
    password_source: str = ""
    tls_cert: str | None = None
    tls_key: str | None = None
    proxy_from: str = ""

    @property
    def probe_host(self) -> str:
        """Where the manager and the healthcheck reach the daemon: loopback for a wildcard bind, else the bind."""
        if self.bind == "0.0.0.0":
            return "127.0.0.1"
        if self.bind == "::":
            return "::1"
        return self.bind


def _bind_address(raw: str) -> str:
    val = raw.strip()
    if val.startswith("[") and val.endswith("]"):
        val = val[1:-1]
    try:
        return str(ipaddress.ip_address(val))
    except ValueError as exc:
        raise ValueError(f"KILN_CONTROL_BIND must be an IP address (0.0.0.0, ::, or one of the container's), got {raw!r}") from exc


def _read_password_file(path_raw: str) -> str:
    path = Path(path_raw)
    try:
        text = path.read_text(encoding="utf-8")
    except OSError as exc:
        raise ValueError(f"KILN_CONTROL_PASSWORD_FILE: cannot read {path}: {exc.strerror or exc}") from exc
    except UnicodeDecodeError as exc:
        raise ValueError(f"KILN_CONTROL_PASSWORD_FILE: {path} is not UTF-8 text") from exc
    # one trailing line end (a Docker secret written with echo); the password itself is taken as it is
    if text.endswith("\r\n"):
        text = text[:-2]
    elif text.endswith("\n"):
        text = text[:-1]
    return text


def proxy_items(raw: str) -> list[str]:
    return [item.strip() for item in raw.split(",") if item.strip()]


def _check_proxy_from(raw: str) -> None:
    for item in proxy_items(raw):
        try:
            net = ipaddress.ip_network(item, strict=False)
        except ValueError as exc:
            raise ValueError(
                f"KILN_CONTROL_PROXY_FROM: {item!r} is not an address; name the proxy's own IP address "
                "(hostnames are not accepted)"
            ) from exc
        if net.num_addresses > 1:
            log_warn(
                f"Control port: KILN_CONTROL_PROXY_FROM names the range {item}; any address in it can claim to be any "
                "client. Name the proxy's one address instead (docker-server.md, Control port)"
            )


def resolve_settings(environ: dict[str, str], query_port: int, state_root: Path) -> ControlSettings:
    """The daemon's settings from the environment; `ValueError` names what is wrong without quoting a secret."""
    raw_port = env_str("KILN_CONTROL_PORT", "", environ).strip()
    port = env_int("KILN_CONTROL_PORT", query_port, environ, minimum=1, maximum=65535) if raw_port else int(query_port)
    if not 1 <= port <= 65535:
        raise ValueError(f"the control port {port} is not a port number")
    bind = _bind_address(env_str("KILN_CONTROL_BIND", DEFAULT_BIND, environ) or DEFAULT_BIND)

    pw_env = environ.get("KILN_CONTROL_PASSWORD")
    pw_file = env_str("KILN_CONTROL_PASSWORD_FILE", "", environ).strip()
    password: str | None = None
    source = ""
    if pw_env and pw_file:
        raise ValueError("set KILN_CONTROL_PASSWORD or KILN_CONTROL_PASSWORD_FILE, not both")
    if pw_env:
        password, source = pw_env, "KILN_CONTROL_PASSWORD"
    elif pw_file:
        password, source = _read_password_file(pw_file), "KILN_CONTROL_PASSWORD_FILE"
    if password is not None and len(password) < PASSWORD_MIN_CHARS:
        # nothing about the password itself, not even its length (this also reaches the healthcheck's output)
        raise ValueError(f"{source}: the password is too short; it needs at least {PASSWORD_MIN_CHARS} characters")

    cert = env_str("KILN_CONTROL_TLS_CERT", "", environ).strip() or None
    key = env_str("KILN_CONTROL_TLS_KEY", "", environ).strip() or None
    if (cert is None) != (key is None):
        raise ValueError("set both KILN_CONTROL_TLS_CERT and KILN_CONTROL_TLS_KEY (PEM files), or neither")
    for name, val in (("KILN_CONTROL_TLS_CERT", cert), ("KILN_CONTROL_TLS_KEY", key)):
        if val is not None and not Path(val).is_file():
            raise ValueError(f"{name}: {val} is not a file")

    proxy_from = ",".join(proxy_items(env_str("KILN_CONTROL_PROXY_FROM", "", environ)))
    _check_proxy_from(proxy_from)

    if env_bool("KILNWARDEN_ENABLED", False, environ):
        kw_port = env_int("KILNWARDEN_PORT", 8080, environ)
        if kw_port == port:
            raise ValueError(f"the control port and KILNWARDEN_PORT are both TCP {port}; give one of them another port")

    return ControlSettings(
        port=port,
        bind=bind,
        state_dir=state_root / STATE_SUBDIR,
        password_file=state_root / PASSWORD_FILE,
        password=password,
        password_source=source,
        tls_cert=cert,
        tls_key=key,
        proxy_from=proxy_from,
    )


def daemon_command(kilnctl: str, settings: ControlSettings) -> list[str]:
    return [kilnctl, "control", "serve", "--host", "docker", "--state", str(settings.state_dir)]


def daemon_env(base: dict[str, str], settings: ControlSettings) -> dict[str, str]:
    """The daemon's environment: the manager's (the /data layout: DATA_DIR, SERVER_DIR, MODS_DIR, CONFIG_DIR,
    BACKUP_DIR, PREFIX_DIR, STATE_DIR) with the control variables resolved: the port and bind as numbers and
    addresses, `KILN_CONTROL_PASSWORD_FILE` read into `KILN_CONTROL_PASSWORD`, blank values left out."""
    env = dict(base)
    for k in CONTROL_VARS:
        env.pop(k, None)
    env["KILN_CONTROL"] = "on"
    env["KILN_CONTROL_PORT"] = str(settings.port)
    env["KILN_CONTROL_BIND"] = settings.bind
    if settings.password is not None:
        env["KILN_CONTROL_PASSWORD"] = settings.password
    if settings.tls_cert and settings.tls_key:
        env["KILN_CONTROL_TLS_CERT"] = settings.tls_cert
        env["KILN_CONTROL_TLS_KEY"] = settings.tls_key
    if settings.proxy_from:
        env["KILN_CONTROL_PROXY_FROM"] = settings.proxy_from
    return env


def game_env(launch_env: dict[str, str], settings: ControlSettings | None) -> dict[str, str]:
    """The game's environment: no control-port secret, and `KILN_CONTROL_PORT` only while the port is on (Kiln.Admin's
    KAP/1 port 0 then skips that number; admin-protocol.md section 1)."""
    env = without_secrets(launch_env)
    env.pop("KILN_CONTROL_PORT", None)
    if settings is not None:
        env["KILN_CONTROL_PORT"] = str(settings.port)
    return env


# ---------------------------------------------------------------------------------------------------------------
# The pin and the health probe


def _der_tlv(buf: bytes, i: int) -> tuple[int, int, int]:
    """(tag, content start, end) of the DER element at `i`."""
    if i + 2 > len(buf):
        raise ValueError("truncated DER")
    tag = buf[i]
    if tag & 0x1F == 0x1F:
        raise ValueError("unexpected high-tag-number DER element")
    n = buf[i + 1]
    i += 2
    if n & 0x80:
        k = n & 0x7F
        if k == 0 or k > 4 or i + k > len(buf):
            raise ValueError("bad DER length")
        n = int.from_bytes(buf[i:i + k], "big")
        i += k
    end = i + n
    if end > len(buf):
        raise ValueError("truncated DER")
    return tag, i, end


def spki_of_cert(der: bytes) -> bytes:
    """The SubjectPublicKeyInfo (whole DER element) of an X.509 certificate."""
    tag, start, _ = _der_tlv(der, 0)
    if tag != 0x30:
        raise ValueError("not a certificate")
    tag, i, _ = _der_tlv(der, start)  # tbsCertificate
    if tag != 0x30:
        raise ValueError("not a certificate")
    tag, _, end = _der_tlv(der, i)
    if tag == 0xA0:  # [0] version
        i = end
    for _ in range(5):  # serialNumber, signature, issuer, validity, subject
        _, _, i = _der_tlv(der, i)
    tag, _, end = _der_tlv(der, i)
    if tag != 0x30:
        raise ValueError("certificate without a public key")
    return der[i:end]


def pin_of_cert(der: bytes) -> str:
    """`sha256//<base64>` of the key (curl's --pinnedpubkey form; control::proto::pin_of_cert)."""
    return "sha256//" + base64.b64encode(hashlib.sha256(spki_of_cert(der)).digest()).decode("ascii")


@dataclass
class Probe:
    ok: bool
    detail: str
    state: str | None = None
    pin: str | None = None


class _TlsConnection(http.client.HTTPConnection):
    def __init__(self, host: str, port: int, timeout: float, proxy_line: bytes | None):
        super().__init__(host, port, timeout=timeout)
        self._proxy_line = proxy_line
        ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
        # loopback liveness only: any certificate (the launcher pins it, section 4)
        ctx.check_hostname = False
        ctx.verify_mode = ssl.CERT_NONE
        ctx.minimum_version = ssl.TLSVersion.TLSv1_3
        self._ctx = ctx

    def connect(self) -> None:
        raw = socket.create_connection((self.host, self.port), self.timeout)
        try:
            if self._proxy_line:
                raw.sendall(self._proxy_line)
            self.sock = self._ctx.wrap_socket(raw, server_hostname=None)
        except BaseException:
            raw.close()
            raise


def needs_proxy_header(host: str, proxy_from: str) -> bool:
    """A probe from an address KILN_CONTROL_PROXY_FROM names must start with a PROXY header (a sidecar proxy on the
    container's loopback); `PROXY UNKNOWN` keeps the prober's own address, as a proxy's own health checks do."""
    try:
        addr = ipaddress.ip_address(host)
    except ValueError:
        return False
    for item in proxy_items(proxy_from):
        try:
            if addr in ipaddress.ip_network(item, strict=False):
                return True
        except (ValueError, TypeError):
            continue
    return False


def probe_health(host: str, port: int, timeout: float = 3.0, proxy_header: bool = False) -> Probe:
    """`GET /v1/health` over TLS 1.3: up when it answers `{ok: true, proto: "kiln-control/1"}`; also the key pin."""
    conn = _TlsConnection(host, port, timeout, b"PROXY UNKNOWN\r\n" if proxy_header else None)
    try:
        conn.connect()
        assert isinstance(conn.sock, ssl.SSLSocket)
        der = conn.sock.getpeercert(binary_form=True)
        pin = pin_of_cert(der) if der else None
        conn.request("GET", "/v1/health", headers={"Connection": "close"})
        resp = conn.getresponse()
        body = resp.read(PROBE_MAX_BODY)
        if resp.status != 200:
            return Probe(False, f"control port answered HTTP {resp.status} on /v1/health", pin=pin)
        doc = json.loads(body.decode("utf-8"))
        if not isinstance(doc, dict) or doc.get("ok") is not True or doc.get("proto") != PROTO:
            return Probe(False, "control port's /v1/health answer is not kiln-control/1", pin=pin)
        state = doc.get("state") if isinstance(doc.get("state"), str) else None
        return Probe(True, f"control port up ({state or 'unknown'})", state=state, pin=pin)
    except (OSError, ssl.SSLError, http.client.HTTPException, ValueError) as exc:
        return Probe(False, f"control port not answering on {host}:{port}: {exc}")
    finally:
        conn.close()


def check_daemon(settings: ControlSettings, timeout: float, probe: Callable[..., Probe] | None = None) -> Probe:
    fn = probe_health if probe is None else probe
    host = settings.probe_host
    return fn(host, settings.port, timeout, needs_proxy_header(host, settings.proxy_from))


# ---------------------------------------------------------------------------------------------------------------
# The daemon child


def _file_ident(path: str) -> tuple[Any, ...]:
    try:
        st = os.stat(path)
    except OSError:
        return (path,)
    return (path, st.st_dev, st.st_ino, st.st_size, st.st_mtime_ns)


def _password_snapshot(path: Path) -> tuple[Any, ...] | None:
    try:
        st = path.stat()
    except OSError:
        return None
    return (st.st_ino, st.st_size, st.st_mtime_ns)


class ControlDaemon:
    """`kilnctl control serve --host docker` as the manager's child: started before the game, restarted with a backoff
    (1 s doubling to 60 s; back to 1 s after a minute up), restarted when its settings or kilnctl change, stopped
    after the game."""

    def __init__(
        self,
        popen_fn: Callable[..., Any] | None = None,
        probe_fn: Callable[..., Probe] | None = None,
        run_fn: Callable[..., subprocess.CompletedProcess[str]] | None = None,
        clock: Callable[[], float] = time.monotonic,
    ):
        self.popen_fn = subprocess.Popen if popen_fn is None else popen_fn
        self.probe_fn = probe_health if probe_fn is None else probe_fn
        self.run_fn = subprocess.run if run_fn is None else run_fn
        self.clock = clock
        self.min_backoff = BACKOFF_MIN_S
        self.ready_timeout = READY_TIMEOUT_S
        self.proc: Any | None = None
        self.settings: ControlSettings | None = None
        self.kilnctl: str | None = None
        self.environ: dict[str, str] = {}
        self._kilnctl_ident: tuple[Any, ...] | None = None
        self._supported: dict[tuple[Any, ...], bool] = {}
        self._failures = 0
        self._started_at: float | None = None
        self.restart_at: float | None = None
        self.last_exit: int | None = None
        self._reaped_rc: int | None = None
        self.pin: str | None = None
        # the generated password file as last seen: a new one is shown once on the container's output
        self._pw_known: tuple[Any, ...] | None = None

    @property
    def pid(self) -> int | None:
        return getattr(self.proc, "pid", None) if self.proc is not None else None

    def running(self) -> bool:
        return self.proc is not None and self._reaped_rc is None and self.proc.poll() is None

    def reap_hooks(self) -> dict[int, Callable[[int], None]]:
        """For the manager's PID 1 reaping: the daemon's exit status when `waitpid(-1)` catches it first."""
        pid = self.pid
        return {pid: self._note_reaped} if pid is not None else {}

    def _note_reaped(self, rc: int) -> None:
        self._reaped_rc = rc

    def ensure(
        self,
        settings: ControlSettings | None,
        kilnctl: str,
        environ: dict[str, str],
        wait: bool = True,
        defer_kilnctl_restart: bool = False,
    ) -> bool:
        """Brings the daemon in line: stopped when `settings` is None, (re)started when they or kilnctl changed.
        `defer_kilnctl_restart`: a running daemon whose only change is a new kilnctl keeps running, and the answer is
        True; the caller calls again without it once what the daemon waits for is answered (the manager's socket)."""
        self.environ = dict(environ)
        if settings is None:
            if self.proc is not None:
                log_info("Control port: off; stopping its daemon")
            self.stop()
            self.settings = None
            return False
        ident = _file_ident(kilnctl)
        if self.proc is not None and self.running():
            if settings == self.settings and ident == self._kilnctl_ident:
                return False
            if defer_kilnctl_restart and settings == self.settings:
                return True
            why = "kilnctl was updated" if settings == self.settings else "its settings changed"
            log_info(f"Control port: restarting its daemon ({why})")
            self.stop()
        elif self.proc is not None:
            # it died and poll() has not seen it yet: the same backoff as there, unless something changed
            self._schedule_restart(self._collect_exit())
        changed = settings != self.settings or ident != self._kilnctl_ident
        self.settings, self.kilnctl, self._kilnctl_ident = settings, kilnctl, ident
        if self.restart_at is not None and not changed:
            return False  # a backoff is running: poll() starts it
        self.restart_at = None
        self._spawn(banner=wait)
        return False

    def _is_supported(self) -> bool:
        assert self.kilnctl is not None
        key = self._kilnctl_ident or (self.kilnctl,)
        if key in self._supported:
            return self._supported[key]
        try:
            res = self.run_fn(
                [self.kilnctl, "control", "serve", "--help"],
                env=self.environ,
                capture_output=True,
                text=True,
                timeout=30,
                check=False,
            )
            ok = res.returncode == 0
        except (OSError, subprocess.TimeoutExpired):
            ok = False
        if not ok:
            log_error(
                f"Control port: KILN_CONTROL=on, but {self.kilnctl} has no control port (`kilnctl control serve`); "
                "it needs Kiln 0.2.0-dev.33.3 or later. The port stays closed until an update brings it"
            )
        self._supported[key] = ok
        return ok

    def _spawn(self, banner: bool) -> None:
        assert self.settings is not None and self.kilnctl is not None
        if not self._is_supported():
            return
        before = _password_snapshot(self.settings.password_file)
        cmd = daemon_command(self.kilnctl, self.settings)
        try:
            self.proc = self.popen_fn(
                cmd,
                env=daemon_env(self.environ, self.settings),
                stdin=subprocess.DEVNULL,
                start_new_session=True,
            )
        except OSError as exc:
            log_error(f"Control port: could not start its daemon: {exc}")
            self.proc = None
            self._schedule_restart(None)
            return
        self._reaped_rc = None
        self._started_at = self.clock()
        log_info(f"Control port: daemon started (pid {self.pid}), TCP {self.settings.bind}:{self.settings.port}")
        if banner:
            probe = self.wait_ready()
            self.print_banner(probe, before)

    def wait_ready(self) -> Probe:
        """Waits up to `ready_timeout` for `/v1/health`, so the port is taken before the game starts."""
        assert self.settings is not None
        deadline = self.clock() + self.ready_timeout
        last = Probe(False, "control port not checked")
        while True:
            last = check_daemon(self.settings, 1.0, self.probe_fn)
            if last.ok:
                self.pin = last.pin or self.pin
                return last
            if not self.running() or self.clock() >= deadline:
                return last
            time.sleep(0.2)

    def print_banner(self, probe: Probe, password_before: tuple[Any, ...] | None) -> None:
        assert self.settings is not None
        s = self.settings
        if not probe.ok:
            log_warn(f"Control port: {probe.detail} (yet); the game starts anyway and the daemon keeps trying")
        log_info("==================== Kiln control port ====================")
        log_info(f"TCP {s.bind}:{s.port} in the container; compose publishes it on KILN_CONTROL_PUBLISH (127.0.0.1 unless set)")
        log_info(f"Certificate pin: {probe.pin or self.pin or 'not known yet (the daemon did not answer)'}")
        shown = False
        self._pw_known = _password_snapshot(s.password_file)
        if s.password is not None:
            log_info(f"Login '{OWNER_LOGIN}': the password is {s.password_source}'s")
        elif _password_snapshot(s.password_file) is not None:
            if _password_snapshot(s.password_file) != password_before:
                try:
                    pw = s.password_file.read_text(encoding="utf-8").strip()
                except OSError:
                    pw = ""
                if pw:
                    # the container's output only: never manager.log
                    console_only(f"Login '{OWNER_LOGIN}', password: {pw}")
                    log_info(f"(shown once; also in {s.password_file}, readable by the server's account only)")
                    shown = True
            if not shown:
                log_info(f"Login '{OWNER_LOGIN}': the generated password is in {s.password_file} (shown when it was made)")
        else:
            log_info(f"Login '{OWNER_LOGIN}': the password was set from the launcher")
        log_info("Link it in the Kiln Launcher: Servers > Link a remote Kiln server")
        log_info("============================================================")

    def _collect_exit(self) -> int | None:
        if self.proc is None:
            return None
        rc = self._reaped_rc if self._reaped_rc is not None else self.proc.poll()
        if rc is None:
            return None
        self.last_exit = rc
        self.proc = None
        self._reaped_rc = None
        return rc

    def _schedule_restart(self, rc: int | None) -> None:
        now = self.clock()
        up = (now - self._started_at) if self._started_at is not None else 0.0
        self._failures = 1 if up >= STABLE_AFTER_S else self._failures + 1
        backoff = min(BACKOFF_MAX_S, self.min_backoff * (2 ** (self._failures - 1)))
        self.restart_at = now + backoff
        what = f"exited with code {rc}" if rc is not None else "did not start"
        log_warn(f"Control port: daemon {what}; starting it again in {backoff:g} s")

    def _show_new_password(self) -> None:
        """A password the daemon made after the banner (it was restarted by the backoff): shown once."""
        s = self.settings
        if s is None or s.password is not None:
            return
        snap = _password_snapshot(s.password_file)
        if snap == self._pw_known:
            return
        self._pw_known = snap
        if snap is None:
            return
        try:
            pw = s.password_file.read_text(encoding="utf-8").strip()
        except OSError:
            return
        if pw:
            console_only(f"Control port: login '{OWNER_LOGIN}', password: {pw}")
            log_info(f"Control port: a new password was made (shown once; also in {s.password_file})")

    def poll(self) -> None:
        """Each manager tick: notices an exit, and starts the daemon again when its backoff is over."""
        if self.settings is None:
            return
        if self.proc is not None:
            if self._reaped_rc is None and self.proc.poll() is None:
                self._show_new_password()
                return
            rc = self._collect_exit()
            self._schedule_restart(rc)
            return
        if self.restart_at is not None and self.clock() >= self.restart_at:
            self.restart_at = None
            self._spawn(banner=False)

    def stop(self) -> None:
        self.restart_at = None
        proc = self.proc
        if proc is None:
            return
        if self._reaped_rc is None and proc.poll() is None:
            try:
                proc.terminate()
                proc.wait(timeout=STOP_TIMEOUT_S)
            except subprocess.TimeoutExpired:
                log_warn("Control port: daemon still running 10 s after SIGTERM; killing it")
                try:
                    proc.kill()
                    proc.wait(timeout=5)
                except Exception:
                    pass
            except Exception:
                pass
        self._collect_exit()
        self.proc = None
        self._started_at = None
