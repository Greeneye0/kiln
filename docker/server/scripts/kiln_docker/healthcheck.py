# SPDX-License-Identifier: MIT
"""Docker HEALTHCHECK implementation: maintenance guard, the hold, kilnctl status, UDP A2S_INFO query, and the control
port's daemon (`GET /v1/health` on loopback while KILN_CONTROL=on)."""

from __future__ import annotations

import os
import socket
import subprocess
import sys
from pathlib import Path
from typing import Callable

from . import control
from .common import data_dirs, env_bool, env_int, read_json_optional
from .config_sync import get_instance_name
from .updater import resolve_kilnctl_bin

A2S_INFO_PAYLOAD = b"\xff\xff\xff\xffTSource Engine Query\x00"


def _pid_alive(pid: int) -> bool:
    if pid <= 0:
        return False
    try:
        os.kill(pid, 0)
        return True
    except ProcessLookupError:
        return False
    except PermissionError:
        return True


def is_maintenance_active(state_dir: Path) -> tuple[bool, str]:
    lock_path = state_dir / "maintenance.lock"
    doc = read_json_optional(lock_path)
    if not isinstance(doc, dict):
        return False, ""
    pid = doc.get("pid")
    if isinstance(pid, int) and not _pid_alive(pid):
        return False, ""
    reason = str(doc.get("reason") or "maintenance")
    return True, reason


def _read_cstr(buf: bytes, offset: int) -> tuple[str, int]:
    end = buf.find(b"\x00", offset)
    if end < 0:
        return buf[offset:].decode("utf-8", errors="replace"), len(buf)
    return buf[offset:end].decode("utf-8", errors="replace"), end + 1


def parse_a2s_info_response(resp: bytes) -> tuple[bool, str]:
    """Validate an S2A_INFO_SRC ('I') reply and extract server name if present."""
    if len(resp) < 6 or resp[:4] != b"\xff\xff\xff\xff":
        return False, "invalid A2S_INFO header"
    header = resp[4:5]
    if header != b"I":
        return False, f"unexpected A2S header byte {header!r}"
    # Byte 5 is protocol version; byte 6+ is null-terminated server name
    name, _ = _read_cstr(resp, 6)
    return True, name or "ok"


def query_a2s_info(host: str = "127.0.0.1", port: int = 15637, timeout: float = 3.0) -> tuple[bool, str]:
    """Perform a UDP A2S_INFO query including Source challenge-response handshake."""
    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    sock.settimeout(timeout)
    try:
        sock.sendto(A2S_INFO_PAYLOAD, (host, port))
        resp, _ = sock.recvfrom(4096)
        if len(resp) >= 9 and resp[:5] == b"\xff\xff\xff\xffA":
            challenge = resp[5:9]
            sock.sendto(A2S_INFO_PAYLOAD + challenge, (host, port))
            resp, _ = sock.recvfrom(4096)
        return parse_a2s_info_response(resp)
    except OSError as exc:
        return False, f"UDP A2S_INFO query failed on {host}:{port}: {exc}"
    finally:
        sock.close()


def resolve_query_target(server_dir: Path, environ: dict[str, str] | None = None) -> tuple[str, int]:
    env = os.environ if environ is None else environ
    port = env_int("QUERY_PORT", 15637, env, minimum=1, maximum=65535)
    host = "127.0.0.1"
    cfg = read_json_optional(server_dir / "enshrouded_server.json")
    if isinstance(cfg, dict):
        cfg_port = cfg.get("queryPort")
        if isinstance(cfg_port, int) and 1 <= cfg_port <= 65535:
            port = cfg_port
        cfg_ip = cfg.get("ip")
        if isinstance(cfg_ip, str) and cfg_ip.strip() and cfg_ip.strip() not in ("0.0.0.0", "::"):
            host = cfg_ip.strip()
    override_host = (env.get("HEALTHCHECK_QUERY_HOST") or "").strip()
    if override_host:
        host = override_host
    return host, port


def read_hold(state_dir: Path) -> dict | None:
    """`/data/state/held.json` (`{by, at}`): a stop from the control port or `kiln-cmd stop` that keeps the server down."""
    try:
        doc = read_json_optional(state_dir / "held.json")
    except (OSError, ValueError):
        return {"by": None}
    if doc is None:
        return None
    return doc if isinstance(doc, dict) else {"by": None}


def check_control(
    server_dir: Path,
    state_dir: Path,
    environ: dict[str, str],
    probe: Callable[..., control.Probe] | None = None,
) -> tuple[bool, str] | None:
    """None while the control port is off; else whether its daemon answers `GET /v1/health` on loopback."""
    try:
        if not control.control_enabled(environ):
            return None
        _host, query_port = resolve_query_target(server_dir, environ)
        settings = control.resolve_settings(environ, query_port, state_dir)
    except ValueError as exc:
        return False, f"control port misconfigured: {exc}"
    timeout_s = float(env_int("HEALTHCHECK_TIMEOUT", 3, environ, minimum=1, maximum=30))
    res = control.check_daemon(settings, timeout_s, probe)
    return res.ok, res.detail


def check_health(
    environ: dict[str, str] | None = None,
    runner: Callable[..., subprocess.CompletedProcess[str]] | None = None,
    udp_querier: Callable[[str, int, float], tuple[bool, str]] | None = None,
    control_probe: Callable[..., control.Probe] | None = None,
) -> tuple[bool, str]:
    env = os.environ if environ is None else environ
    dirs = data_dirs(env)
    server_dir = dirs["server"]
    state_dir = dirs["state"]

    maint, reason = is_maintenance_active(state_dir)
    if maint:
        if reason.startswith("initial-"):
            return False, f"starting ({reason})"
        return True, f"maintenance active ({reason})"

    hold = read_hold(state_dir)
    if hold is not None:
        # a customer's Stop: healthy, so an orchestrator does not restart the container to undo it
        who = f" by {hold.get('by')}" if hold.get("by") else ""
        ctl = check_control(server_dir, state_dir, env, control_probe)
        if ctl is not None and not ctl[0]:
            return False, ctl[1]
        return True, f"held stopped{who}" + (f"; {ctl[1]}" if ctl else "")

    instance = get_instance_name(env)
    kilnctl = resolve_kilnctl_bin(state_dir)
    run_fn = subprocess.run if runner is None else runner

    try:
        res = run_fn(
            [kilnctl, "status", instance],
            env=control.without_secrets(dict(env)),
            capture_output=True,
            text=True,
            timeout=5,
            check=False,
        )
    except (OSError, subprocess.TimeoutExpired) as exc:
        return False, f"kilnctl status failed: {exc}"

    if res.returncode != 0:
        detail = (res.stderr or res.stdout or "").strip()
        return False, f"kilnctl status exited {res.returncode}: {detail}"

    if not env_bool("HEALTHCHECK_QUERY", True, env):
        detail = "kilnctl status ok (UDP query disabled)"
    else:
        host, port = resolve_query_target(server_dir, env)
        timeout_s = float(env_int("HEALTHCHECK_TIMEOUT", 3, env, minimum=1, maximum=30))
        querier = query_a2s_info if udp_querier is None else udp_querier
        ok, info = querier(host, port, timeout_s)
        if not ok:
            return False, info
        detail = f"healthy ({info})"

    ctl = check_control(server_dir, state_dir, env, control_probe)
    if ctl is not None:
        if not ctl[0]:
            return False, ctl[1]
        detail += f"; {ctl[1]}"
    return True, detail


def main(argv: list[str] | None = None) -> int:
    _ = argv
    ok, detail = check_health()
    if ok:
        print(detail)
        return 0
    print(detail, file=sys.stderr)
    return 1


if __name__ == "__main__":
    raise SystemExit(main())
