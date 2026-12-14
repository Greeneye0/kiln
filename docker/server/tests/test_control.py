# SPDX-License-Identifier: MIT
"""The control port's environment, the key pin, the loopback health probe, the daemon child's backoff and the banner
(control-port.md section 8). Test passwords are throwaway values."""

from __future__ import annotations

import base64
import contextlib
import hashlib
import io
import json
import shutil
import socket
import ssl
import subprocess
import tempfile
import threading
import unittest
from pathlib import Path
from typing import Any

import helpers  # noqa: F401
from helpers import make_env_for_root

from kiln_docker import common, control

THROWAWAY_PW = "test-only-pw-0123456789"


def make_cert(folder: Path) -> tuple[Path, Path]:
    """A throwaway ECDSA P-256 certificate, as the daemon makes (openssl CLI)."""
    key, cert = folder / "key.pem", folder / "cert.pem"
    subprocess.run(
        ["openssl", "req", "-x509", "-newkey", "ec", "-pkeyopt", "ec_paramgen_curve:prime256v1", "-nodes",
         "-keyout", str(key), "-out", str(cert), "-days", "1", "-subj", "/CN=Kiln control port"],
        check=True, capture_output=True,
    )
    return key, cert


def openssl_pin(cert: Path) -> str:
    pub = subprocess.run(["openssl", "x509", "-in", str(cert), "-pubkey", "-noout"], check=True, capture_output=True).stdout
    der = subprocess.run(["openssl", "pkey", "-pubin", "-outform", "DER"], input=pub, check=True, capture_output=True).stdout
    return "sha256//" + base64.b64encode(hashlib.sha256(der).digest()).decode("ascii")


class _HealthServer(threading.Thread):
    """A TLS 1.3 stand-in for the daemon's `/v1/health` (optionally behind a PROXY header)."""

    def __init__(self, key: Path, cert: Path, body: dict[str, Any], expect_proxy: bool = False):
        super().__init__(daemon=True)
        ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        ctx.minimum_version = ssl.TLSVersion.TLSv1_3
        ctx.load_cert_chain(str(cert), str(key))
        self.ctx = ctx
        self.body = body
        self.expect_proxy = expect_proxy
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        self.sock.bind(("127.0.0.1", 0))
        self.sock.listen(4)
        self.sock.settimeout(5)
        self.port = self.sock.getsockname()[1]
        self.paths: list[str] = []
        self.proxy_lines: list[bytes] = []

    def run(self) -> None:
        while True:
            try:
                raw, _ = self.sock.accept()
            except OSError:
                return
            try:
                raw.settimeout(5)
                if self.expect_proxy:
                    line = b""
                    while not line.endswith(b"\r\n"):
                        line += raw.recv(1)
                    self.proxy_lines.append(line)
                tls = self.ctx.wrap_socket(raw, server_side=True)
                req = b""
                while b"\r\n\r\n" not in req:
                    chunk = tls.recv(4096)
                    if not chunk:
                        break
                    req += chunk
                self.paths.append(req.split(b" ")[1].decode())
                body = json.dumps(self.body).encode()
                tls.sendall(b"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: "
                            + str(len(body)).encode() + b"\r\nConnection: close\r\n\r\n" + body)
                tls.close()
            except (OSError, ssl.SSLError):
                raw.close()

    def stop(self) -> None:
        self.sock.close()


class EnvironmentTests(unittest.TestCase):
    def test_off_by_default_and_on_values(self) -> None:
        self.assertFalse(control.control_enabled({}))
        for off in ("", "off", "OFF", "false", "0", "no"):
            self.assertFalse(control.control_enabled({"KILN_CONTROL": off}))
        for on in ("on", "ON", "true", "1", "yes"):
            self.assertTrue(control.control_enabled({"KILN_CONTROL": on}))
        with self.assertRaises(ValueError):
            control.control_enabled({"KILN_CONTROL": "maybe"})

    def test_settings_default_to_the_query_port_and_validate(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            state = Path(td)
            s = control.resolve_settings({}, 15637, state)
            self.assertEqual((s.port, s.bind, s.probe_host), (15637, "0.0.0.0", "127.0.0.1"))
            self.assertEqual(s.state_dir, state / "control")
            self.assertEqual(s.password_file, state / "control-password.txt")
            self.assertIsNone(s.password)

            s2 = control.resolve_settings({"KILN_CONTROL_PORT": "16000", "KILN_CONTROL_BIND": "[::]"}, 15637, state)
            self.assertEqual((s2.port, s2.bind, s2.probe_host), (16000, "::", "::1"))
            for bad in ({"KILN_CONTROL_PORT": "0"}, {"KILN_CONTROL_PORT": "70000"}, {"KILN_CONTROL_PORT": "x"},
                        {"KILN_CONTROL_BIND": "example.com"},
                        {"KILN_CONTROL_TLS_CERT": "/nonexistent/c.pem"},
                        {"KILN_CONTROL_TLS_CERT": "/nonexistent/c.pem", "KILN_CONTROL_TLS_KEY": "/nonexistent/k.pem"},
                        {"KILN_CONTROL_PROXY_FROM": "traefik"},
                        {"KILNWARDEN_ENABLED": "true", "KILNWARDEN_PORT": "15637"}):
                with self.assertRaises(ValueError, msg=str(bad)):
                    control.resolve_settings(bad, 15637, state)
            self.assertEqual(
                control.resolve_settings({"KILN_CONTROL_PROXY_FROM": " 172.18.0.10 , ,::1"}, 15637, state).proxy_from,
                "172.18.0.10,::1",
            )

    def test_passwords_from_the_environment_or_a_file_never_in_messages(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            state = Path(td)
            s = control.resolve_settings({"KILN_CONTROL_PASSWORD": THROWAWAY_PW}, 15637, state)
            self.assertEqual((s.password, s.password_source), (THROWAWAY_PW, "KILN_CONTROL_PASSWORD"))
            self.assertNotIn(THROWAWAY_PW, repr(s))

            secret = state / "secret"
            secret.write_text(THROWAWAY_PW + "\n")
            s2 = control.resolve_settings({"KILN_CONTROL_PASSWORD_FILE": str(secret)}, 15637, state)
            self.assertEqual((s2.password, s2.password_source), (THROWAWAY_PW, "KILN_CONTROL_PASSWORD_FILE"))

            with self.assertRaises(ValueError):
                control.resolve_settings({"KILN_CONTROL_PASSWORD": THROWAWAY_PW, "KILN_CONTROL_PASSWORD_FILE": str(secret)}, 15637, state)
            with self.assertRaises(ValueError) as short:
                control.resolve_settings({"KILN_CONTROL_PASSWORD": "short-pw"}, 15637, state)
            self.assertIn("too short", str(short.exception))
            self.assertNotIn("short-pw", str(short.exception))
            self.assertNotIn("8", str(short.exception))  # not even its length (the healthcheck shows this message)
            with self.assertRaises(ValueError):
                control.resolve_settings({"KILN_CONTROL_PASSWORD_FILE": str(state / "missing")}, 15637, state)

    def test_daemon_and_game_environments(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            state = Path(td)
            secret = state / "secret"
            secret.write_text(THROWAWAY_PW + "\r\n")
            base = {
                "PATH": "/usr/bin",
                "STATE_DIR": str(state),
                "KILN_CONTROL": "on",
                "KILN_CONTROL_PASSWORD_FILE": str(secret),
                "KILN_CONTROL_PROXY_FROM": "  ",
            }
            s = control.resolve_settings(base, 15637, state)
            d_env = control.daemon_env(base, s)
            self.assertEqual(d_env["KILN_CONTROL_PASSWORD"], THROWAWAY_PW)
            self.assertNotIn("KILN_CONTROL_PASSWORD_FILE", d_env)
            self.assertNotIn("KILN_CONTROL_PROXY_FROM", d_env)
            self.assertEqual((d_env["KILN_CONTROL_PORT"], d_env["KILN_CONTROL_BIND"]), ("15637", "0.0.0.0"))
            self.assertEqual(d_env["STATE_DIR"], str(state))
            self.assertEqual(
                control.daemon_command("/k/kilnctl", s),
                ["/k/kilnctl", "control", "serve", "--host", "docker", "--state", str(state / "control")],
            )

            game_on = control.game_env({**base, "KILN_CONTROL_PASSWORD": THROWAWAY_PW}, s)
            self.assertEqual(game_on["KILN_CONTROL_PORT"], "15637")
            self.assertNotIn("KILN_CONTROL_PASSWORD", game_on)
            self.assertNotIn("KILN_CONTROL_PASSWORD_FILE", game_on)
            game_off = control.game_env({**base, "KILN_CONTROL_PORT": "15637"}, None)
            self.assertNotIn("KILN_CONTROL_PORT", game_off)

    def test_proxy_header_only_from_a_named_address(self) -> None:
        self.assertFalse(control.needs_proxy_header("127.0.0.1", ""))
        self.assertFalse(control.needs_proxy_header("127.0.0.1", "172.18.0.10"))
        self.assertTrue(control.needs_proxy_header("127.0.0.1", "172.18.0.10,127.0.0.1"))
        self.assertTrue(control.needs_proxy_header("::1", "::1/128"))


@unittest.skipUnless(shutil.which("openssl"), "needs the openssl CLI to make a throwaway certificate")
class PinAndProbeTests(unittest.TestCase):
    def test_pin_matches_curls_pinnedpubkey_recipe(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            key, cert = make_cert(Path(td))
            der = ssl.PEM_cert_to_DER_cert(cert.read_text())
            self.assertEqual(control.pin_of_cert(der), openssl_pin(cert))
            with self.assertRaises(ValueError):
                control.pin_of_cert(der[:40])

    def test_probe_reads_health_and_the_pin_over_tls13(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            key, cert = make_cert(Path(td))
            srv = _HealthServer(key, cert, {"ok": True, "proto": "kiln-control/1", "state": "held"})
            srv.start()
            try:
                p = control.probe_health("127.0.0.1", srv.port, 3.0)
                self.assertTrue(p.ok, p.detail)
                self.assertEqual(p.state, "held")
                self.assertEqual(p.pin, openssl_pin(cert))
                self.assertEqual(srv.paths, ["/v1/health"])
            finally:
                srv.stop()

            other = _HealthServer(key, cert, {"ok": True, "proto": "something-else"})
            other.start()
            try:
                self.assertFalse(control.probe_health("127.0.0.1", other.port, 3.0).ok)
            finally:
                other.stop()

            # nothing listening
            with socket.socket() as s:
                s.bind(("127.0.0.1", 0))
                free = s.getsockname()[1]
            self.assertFalse(control.probe_health("127.0.0.1", free, 1.0).ok)

    def test_probe_sends_a_proxy_header_when_loopback_is_a_named_proxy(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            key, cert = make_cert(Path(td))
            srv = _HealthServer(key, cert, {"ok": True, "proto": "kiln-control/1", "state": "running"}, expect_proxy=True)
            srv.start()
            try:
                s = control.resolve_settings({"KILN_CONTROL_PORT": str(srv.port), "KILN_CONTROL_PROXY_FROM": "127.0.0.1"}, 15637, Path(td))
                p = control.check_daemon(s, 3.0)
                self.assertTrue(p.ok, p.detail)
                self.assertEqual(srv.proxy_lines, [b"PROXY UNKNOWN\r\n"])
            finally:
                srv.stop()


class _FakeProc:
    _next = 5000

    def __init__(self) -> None:
        _FakeProc._next += 1
        self.pid = _FakeProc._next
        self.rc: int | None = None
        self.terminated = False

    def poll(self) -> int | None:
        return self.rc

    def terminate(self) -> None:
        self.terminated = True
        self.rc = -15

    def kill(self) -> None:
        self.rc = -9

    def wait(self, timeout: float | None = None) -> int | None:
        return self.rc


class DaemonTests(unittest.TestCase):
    def _daemon(self, supported: bool = True) -> tuple[control.ControlDaemon, list[list[str]], list[_FakeProc], list[float]]:
        now = [1000.0]
        launches: list[list[str]] = []
        procs: list[_FakeProc] = []

        def popen(cmd: list[str], **kw: Any) -> _FakeProc:
            self.assertTrue(kw.get("start_new_session"))
            launches.append(cmd)
            p = _FakeProc()
            procs.append(p)
            return p

        runs: list[list[str]] = []

        def run(cmd: list[str], **_kw: Any) -> subprocess.CompletedProcess[str]:
            runs.append(cmd)
            return subprocess.CompletedProcess(cmd, 0 if supported else 2, "", "")

        d = control.ControlDaemon(
            popen_fn=popen,
            probe_fn=lambda *_a: control.Probe(True, "up", "running", "sha256//test"),
            run_fn=run,
            clock=lambda: now[0],
        )
        d.runs = runs  # type: ignore[attr-defined]
        return d, launches, procs, now

    def test_backoff_doubles_to_a_minute_and_resets_after_a_stable_minute(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            kilnctl = Path(td) / "kilnctl"
            kilnctl.write_text("#!/bin/sh\n")
            s = control.resolve_settings({}, 15637, Path(td))
            d, launches, procs, now = self._daemon()
            with contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(io.StringIO()):
                d.ensure(s, str(kilnctl), {})
                self.assertEqual(len(launches), 1)
                waits = []
                for _ in range(8):
                    procs[-1].rc = 1
                    d.poll()
                    self.assertIsNone(d.proc)
                    waits.append(d.restart_at - now[0])
                    now[0] = d.restart_at
                    d.poll()
                self.assertEqual(waits, [1, 2, 4, 8, 16, 32, 60, 60])
                self.assertEqual(len(launches), 9)
                self.assertEqual(d.last_exit, 1)
                # a minute up: the next failure starts from 1 s again
                now[0] += 61
                procs[-1].rc = 3
                d.poll()
                self.assertEqual(d.restart_at - now[0], 1)
                # the same settings and kilnctl while a backoff runs: ensure leaves it to poll
                d.ensure(s, str(kilnctl), {})
                self.assertEqual(len(launches), 9)

    def test_a_death_ensure_sees_first_waits_its_backoff_too(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            kilnctl = Path(td) / "kilnctl"
            kilnctl.write_text("#!/bin/sh\n")
            s = control.resolve_settings({}, 15637, Path(td))
            d, launches, procs, now = self._daemon()
            with contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(io.StringIO()):
                d.ensure(s, str(kilnctl), {})
                procs[-1].rc = 1
                d.ensure(s, str(kilnctl), {})  # a game start, before poll() saw the exit
                self.assertEqual(len(launches), 1)
                self.assertEqual((d.last_exit, d.restart_at - now[0]), (1, 1))
                now[0] = d.restart_at
                d.poll()
                self.assertEqual(len(launches), 2)
                # a new kilnctl does not wait for the backoff
                procs[-1].rc = 1
                kilnctl.write_text("#!/bin/sh\n# a newer kilnctl\n")
                d.ensure(s, str(kilnctl), {})
                self.assertEqual(len(launches), 3)
                self.assertIsNone(d.restart_at)

    def test_restarted_when_kilnctl_or_settings_change_and_stopped_when_off(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            kilnctl = Path(td) / "kilnctl"
            kilnctl.write_text("#!/bin/sh\n")
            s = control.resolve_settings({}, 15637, Path(td))
            d, launches, procs, _now = self._daemon()
            with contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(io.StringIO()):
                d.ensure(s, str(kilnctl), {})
                d.ensure(s, str(kilnctl), {})
                self.assertEqual(len(launches), 1)
                kilnctl.write_text("#!/bin/sh\n# a newer kilnctl\n")
                d.ensure(s, str(kilnctl), {})
                self.assertTrue(procs[0].terminated)
                self.assertEqual(len(launches), 2)
                d.ensure(control.resolve_settings({"KILN_CONTROL_PORT": "16000"}, 15637, Path(td)), str(kilnctl), {})
                self.assertTrue(procs[1].terminated)
                self.assertEqual(launches[-1][:3], [str(kilnctl), "control", "serve"])
                d.ensure(None, str(kilnctl), {})
                self.assertTrue(procs[2].terminated)
                self.assertIsNone(d.proc)
                self.assertEqual(len(launches), 3)

    def test_a_kilnctl_without_the_control_port_is_not_started(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            kilnctl = Path(td) / "kilnctl"
            kilnctl.write_text("#!/bin/sh\n")
            s = control.resolve_settings({}, 15637, Path(td))
            d, launches, _procs, _now = self._daemon(supported=False)
            err = io.StringIO()
            with contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(err):
                d.ensure(s, str(kilnctl), {})
                d.ensure(s, str(kilnctl), {})
                d.poll()
            self.assertEqual(launches, [])
            self.assertEqual(err.getvalue().count("has no control port"), 1)
            self.assertEqual(len(d.runs), 1)  # type: ignore[attr-defined]

    def test_a_generated_password_goes_to_the_container_output_once_never_the_log_file(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            kilnctl = root / "kilnctl"
            kilnctl.write_text("#!/bin/sh\n")
            s = control.resolve_settings({}, 15637, root)
            log_file = root / "logs" / "manager.log"
            d, _launches, procs, _now = self._daemon()

            def popen(cmd: list[str], **_kw: Any) -> _FakeProc:
                # the daemon writes the password file when it makes the owner login (its first start; init_state)
                if not s.password_file.exists():
                    s.password_file.write_text("abcd-efgh-jkmn-pqrs-tuvw-xyz2\n")
                p = _FakeProc()
                procs.append(p)
                return p

            d.popen_fn = popen
            out = io.StringIO()
            common.set_log_file(log_file)
            try:
                with contextlib.redirect_stdout(out), contextlib.redirect_stderr(io.StringIO()):
                    d.ensure(s, str(kilnctl), {})
                    d.poll()
                    procs[-1].rc = 1
                    d.poll()
                    _now[0] = d.restart_at
                    d.poll()  # restarted: the password is not shown again
                    d.poll()
            finally:
                common.set_log_file(None)
            self.assertEqual(out.getvalue().count("abcd-efgh-jkmn-pqrs-tuvw-xyz2"), 1)
            self.assertIn("sha256//test", out.getvalue())
            logged = log_file.read_text()
            self.assertIn("Certificate pin: sha256//test", logged)
            self.assertNotIn("abcd-efgh", logged)

            # a password from the environment is never shown
            out2 = io.StringIO()
            s2 = control.resolve_settings({"KILN_CONTROL_PASSWORD": THROWAWAY_PW}, 15637, root)
            d2, *_ = self._daemon()
            with contextlib.redirect_stdout(out2), contextlib.redirect_stderr(io.StringIO()):
                d2.ensure(s2, str(kilnctl), {})
            self.assertNotIn(THROWAWAY_PW, out2.getvalue())
            self.assertIn("KILN_CONTROL_PASSWORD's", out2.getvalue())


class LogFileTests(unittest.TestCase):
    def test_rotates_by_size_into_three_files(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            path = Path(td) / "logs" / "manager.log"
            common.set_log_file(path, max_bytes=200, backups=2)
            try:
                with contextlib.redirect_stdout(io.StringIO()):
                    for i in range(40):
                        common.log_info(f"line {i:03d} " + "x" * 20)
            finally:
                common.set_log_file(None)
            names = sorted(p.name for p in path.parent.iterdir())
            self.assertEqual(names, ["manager.log", "manager.log.1", "manager.log.2"])
            self.assertIn("line 039", path.read_text())
            self.assertTrue(all(p.stat().st_size <= 200 for p in path.parent.iterdir()))
            self.assertEqual(path.stat().st_mode & 0o777, 0o600)


if __name__ == "__main__":
    unittest.main()
