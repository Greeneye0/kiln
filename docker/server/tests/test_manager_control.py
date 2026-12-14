# SPDX-License-Identifier: MIT
"""The manager's side of the control port (control-port.md section 8): the hold, manager-state.json, the daemon child,
the new socket commands, kiln-cmd start/stop, restore, manager.log and the healthcheck while held. Test passwords are
throwaway values."""

from __future__ import annotations

import contextlib
import io
import json
import os
import socket
import stat
import subprocess
import tempfile
import threading
import time
import unittest
from pathlib import Path
from typing import Any, Callable
from unittest import mock

import helpers  # noqa: F401
from helpers import make_env_for_root

from kiln_docker import common, control, healthcheck, manager

THROWAWAY_PW = "test-only-pw-0123456789"
QUERY_PORT = 25637


def wait_for(cond: Callable[[], bool], timeout: float = 5.0) -> bool:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if cond():
            return True
        time.sleep(0.02)
    return cond()


class _Proc:
    _next = 7000

    def __init__(self, events: list[str], name: str) -> None:
        _Proc._next += 1
        self.pid = _Proc._next
        self.rc: int | None = None
        self.events = events
        self.name = name

    def poll(self) -> int | None:
        return self.rc

    def terminate(self) -> None:
        self.events.append(f"{self.name}-terminate")
        self.rc = -15

    def kill(self) -> None:
        self.rc = -9

    def wait(self, timeout: float | None = None) -> int:
        _ = timeout
        return 0 if self.rc is None else self.rc


class _Harness:
    """A ServerManager whose game, daemon, kilnctl, update, backup and restore are fakes recording what happened."""

    def __init__(self, root: Path, control_on: bool = True, **extra_env: str) -> None:
        env_extra = {
            "UPDATE_ON_START": "false",
            "BACKUP_ON_STOP": "false",
            "BACKUP_CRON": "off",
            "REQUIRE_NTSYNC": "false",
            "QUERY_PORT": str(QUERY_PORT),
        }
        if control_on:
            env_extra.update({"KILN_CONTROL": "on", "KILN_CONTROL_PASSWORD": THROWAWAY_PW})
        env_extra.update(extra_env)
        self.root = root
        self.env = make_env_for_root(root, **env_extra)
        (root / "server" / "enshrouded_server.exe").write_bytes(b"MZ-stub")
        self.kilnctl = root / "state" / "kiln" / "bin" / "kilnctl"
        self.kilnctl.parent.mkdir(parents=True, exist_ok=True)
        self.kilnctl.write_text("#!/bin/sh\n")
        self.kilnctl.chmod(0o755)

        self.events: list[str] = []
        self.runs: list[tuple[list[str], dict[str, str]]] = []
        self.games: list[tuple[list[str], dict[str, str], _Proc]] = []
        self.daemons: list[tuple[list[str], dict[str, str], _Proc]] = []
        self.update_hook: Callable[..., Any] | None = None
        self.backups: list[str] = []
        self.restores: list[tuple[Path, bool]] = []
        self.mgr: manager.ServerManager | None = None
        self.thread: threading.Thread | None = None
        self.rc: list[int] = []

    def new_manager(self) -> manager.ServerManager:
        def game_popen(cmd: list[str], env: dict[str, str] | None = None, **_kw: Any) -> _Proc:
            p = _Proc(self.events, "game")
            self.events.append("game")
            self.games.append((cmd, dict(env or {}), p))
            return p

        def daemon_popen(cmd: list[str], env: dict[str, str] | None = None, **kw: Any) -> _Proc:
            assert kw.get("start_new_session")
            p = _Proc(self.events, "daemon")
            self.events.append("daemon")
            self.daemons.append((cmd, dict(env or {}), p))
            return p

        def run(cmd: list[str], **kw: Any) -> subprocess.CompletedProcess[str]:
            self.runs.append((list(cmd), dict(kw.get("env") or {})))
            if cmd[1:4] == ["control", "serve", "--help"]:
                return subprocess.CompletedProcess(cmd, 0, "usage", "")
            if len(cmd) > 1 and cmd[1] == "stop":
                self.events.append("game-stop")
                if self.games:
                    self.games[-1][2].rc = 0
            return subprocess.CompletedProcess(cmd, 0, "", "")

        def update(**kw: Any) -> None:
            if self.update_hook is not None:
                self.update_hook(**kw)

        def backup(*_a: Any, reason: str = "", **_kw: Any) -> dict[str, Any]:
            self.events.append(f"backup:{reason}")
            self.backups.append(reason)
            return {"archive": f"enshrouded-kiln-20261214T000000Z-{reason}.tar.zst"}

        def restore(archive: Path, *_a: Any, server_running_check: Callable[[], bool] | None = None) -> None:
            self.events.append("restore")
            self.restores.append((archive, bool(server_running_check and server_running_check())))

        self.mgr = manager.ServerManager(
            environ=self.env,
            popen_fn=game_popen,
            run_fn=run,
            ensure_prefix_fn=lambda *_: None,
            preflight_fn=lambda *_: None,
            update_fn=update,
            backup_fn=backup,
            control_popen_fn=daemon_popen,
            control_probe_fn=lambda *_a: control.Probe(True, "control port answers (running)", "running", "sha256//test"),
            restore_fn=restore,
        )
        return self.mgr

    def start(self) -> manager.ServerManager:
        mgr = self.new_manager()
        self.rc = []
        self.thread = threading.Thread(target=lambda: self.rc.append(mgr.run_forever()), daemon=True)
        self.thread.start()
        sock = self.root / "state" / "manager.sock"
        assert wait_for(lambda: sock.exists() and mgr.state_snapshot().get("state") in ("running", "held")), mgr.state_snapshot()
        return mgr

    def stop(self) -> None:
        assert self.mgr is not None and self.thread is not None
        self.mgr.request_stop()
        self.thread.join(timeout=10)
        assert not self.thread.is_alive()

    def send(self, req: dict[str, Any], timeout: float = 10.0) -> dict[str, Any]:
        resp = manager.send_socket_command(req, environ=self.env, timeout=timeout)
        assert resp is not None
        return resp

    def state_file(self) -> dict[str, Any]:
        return json.loads((self.root / "state" / "manager-state.json").read_text())


@contextlib.contextmanager
def quiet() -> Any:
    with contextlib.redirect_stdout(io.StringIO()) as out, contextlib.redirect_stderr(io.StringIO()):
        yield out


class DaemonChildTests(unittest.TestCase):
    def test_started_before_the_game_only_when_on_and_stopped_after_it(self) -> None:
        with tempfile.TemporaryDirectory() as td, quiet():
            h = _Harness(Path(td))
            h.start()
            self.assertTrue(wait_for(lambda: len(h.games) == 1))
            self.assertEqual(h.events[:2], ["daemon", "game"])

            cmd, denv, _ = h.daemons[0]
            self.assertEqual(cmd, [str(h.kilnctl), "control", "serve", "--host", "docker", "--state", str(Path(td) / "state" / "control")])
            self.assertEqual(denv["KILN_CONTROL_PORT"], str(QUERY_PORT))
            self.assertEqual(denv["KILN_CONTROL_PASSWORD"], THROWAWAY_PW)
            self.assertEqual(denv["KILN_CONTROL_BIND"], "0.0.0.0")

            _, genv, _ = h.games[0]
            self.assertEqual(genv["KILN_CONTROL_PORT"], str(QUERY_PORT))  # Kiln.Admin's port 0 skips it
            self.assertNotIn("KILN_CONTROL_PASSWORD", genv)
            self.assertNotIn("KILN_CONTROL_PASSWORD_FILE", genv)

            h.stop()
            self.assertLess(h.events.index("game-stop"), h.events.index("daemon-terminate"))
            # the password reaches the daemon only: not kilnctl (stop, the --help probe), nor the manager's own copy
            self.assertTrue(any(c[1] == "stop" for c, _ in h.runs))
            for c, e in h.runs:
                self.assertNotIn("KILN_CONTROL_PASSWORD", e, c)
            assert h.mgr is not None
            self.assertNotIn("KILN_CONTROL_PASSWORD", h.mgr.environ)

    def test_off_starts_no_daemon_and_the_game_gets_no_control_port(self) -> None:
        with tempfile.TemporaryDirectory() as td, quiet():
            h = _Harness(Path(td), control_on=False, KILN_CONTROL_PORT="26000")
            h.start()
            self.assertTrue(wait_for(lambda: len(h.games) == 1))
            h.stop()
            self.assertEqual(h.daemons, [])
            self.assertNotIn("KILN_CONTROL_PORT", h.games[0][1])

    def test_a_daemon_that_exits_is_started_again_after_a_backoff_and_the_game_keeps_running(self) -> None:
        with tempfile.TemporaryDirectory() as td, quiet():
            h = _Harness(Path(td))
            mgr = h.start()
            mgr._control.min_backoff = 0.05
            self.assertTrue(wait_for(lambda: len(h.games) == 1))
            h.daemons[0][2].rc = 1
            self.assertTrue(wait_for(lambda: len(h.daemons) == 2))
            self.assertEqual(mgr._control.last_exit, 1)
            h.daemons[1][2].rc = 1
            self.assertTrue(wait_for(lambda: len(h.daemons) == 3))
            self.assertEqual(len(h.games), 1)
            h.stop()

    def test_an_update_that_replaces_kilnctl_restarts_the_daemon_also_while_held(self) -> None:
        with tempfile.TemporaryDirectory() as td, quiet():
            h = _Harness(Path(td))
            h.start()
            self.assertEqual(h.send({"cmd": "stop", "by": "test"})["held"], True)

            def replace_kilnctl(**_kw: Any) -> None:
                new = h.kilnctl.with_name("kilnctl.new")
                new.write_text("#!/bin/sh\n# a newer kilnctl\n")
                new.chmod(0o755)
                os.replace(new, h.kilnctl)

            h.update_hook = replace_kilnctl
            with mock.patch.object(manager, "CONTROL_RESTART_GRACE_S", 0.2):
                self.assertTrue(h.send({"cmd": "update", "by": "test"})["ok"])
                self.assertTrue(wait_for(lambda: len(h.daemons) == 2))
            self.assertIn("daemon-terminate", h.events)
            self.assertEqual(len(h.games), 1)  # still held
            h.stop()

    def test_an_update_over_the_socket_answers_before_its_new_kilnctl_restarts_the_daemon(self) -> None:
        # control port end to end (lane E review): the daemon that asked for the update was restarted under its own
        # request, so the update's task went with it and the launcher, following it, said the update failed
        for fails in (False, True):
            with self.subTest(fails=fails), tempfile.TemporaryDirectory() as td, quiet():
                h = _Harness(Path(td))
                h.start()
                self.assertTrue(wait_for(lambda: len(h.games) == 1))

                def replace_kilnctl(**kw: Any) -> None:
                    new = h.kilnctl.with_name("kilnctl.new")
                    new.write_text("#!/bin/sh\n# a newer kilnctl\n")
                    new.chmod(0o755)
                    os.replace(new, h.kilnctl)
                    # as apply_coordinated_update does at its end, also after a failure
                    kw["stop_server_cb"]()
                    kw["start_server_cb"]()
                    if fails:
                        raise RuntimeError("kilnctl deploy failed: the test says no")

                h.update_hook = replace_kilnctl
                with mock.patch.object(manager, "CONTROL_RESTART_GRACE_S", 1.5):
                    resp = h.send({"cmd": "update", "by": "test"})
                    # the answer reached the daemon that asked, which still runs
                    self.assertEqual(resp["ok"], not fails, resp)
                    self.assertEqual(len(h.daemons), 1)
                    self.assertNotIn("daemon-terminate", h.events)
                    self.assertEqual(len(h.games), 2)  # the game started again (on the old daemon's port)
                    # then the new kilnctl's daemon
                    self.assertTrue(wait_for(lambda: len(h.daemons) == 2))
                self.assertIn("daemon-terminate", h.events)
                self.assertEqual(len(h.games), 2)
                h.stop()

    def test_an_update_does_not_start_the_server_again_while_the_container_stops_or_held(self) -> None:
        with tempfile.TemporaryDirectory() as td, quiet():
            h = _Harness(Path(td))
            mgr = h.new_manager()
            mgr.set_held("test")
            mgr._start_after_update()
            mgr.clear_held()
            mgr._stop_event.set()
            mgr._start_after_update()
            self.assertEqual(h.games, [])
            mgr._stop_event.clear()
            mgr._start_after_update()
            self.assertEqual(len(h.games), 1)

    def test_a_request_that_fails_is_logged_as_well_as_answered(self) -> None:
        # control port end to end (lane E): an update that failed and restarted the daemon left no trace of why
        with tempfile.TemporaryDirectory() as td, quiet():
            h = _Harness(Path(td))
            h.start()

            def fail(**_kw: Any) -> None:
                raise RuntimeError("kilnctl deploy failed: the test says no")

            h.update_hook = fail
            resp = h.send({"cmd": "update", "by": "test"})
            self.assertEqual(resp["ok"], False)
            self.assertIn("the test says no", resp["error"])
            log = (Path(td) / "state" / "logs" / "manager.log").read_text()
            self.assertIn("update over the manager socket failed: kilnctl deploy failed: the test says no", log)
            h.stop()


class HoldTests(unittest.TestCase):
    def test_socket_stop_holds_start_clears_and_the_hold_outlives_the_manager(self) -> None:
        with tempfile.TemporaryDirectory() as td, quiet():
            root = Path(td)
            h = _Harness(root)
            h.start()
            self.assertTrue(wait_for(lambda: len(h.games) == 1))

            resp = h.send({"cmd": "stop", "by": "test-launcher"})
            self.assertTrue(resp["ok"])
            self.assertTrue(resp["held"])
            self.assertEqual(resp["state"]["state"], "held")
            held = json.loads((root / "state" / "held.json").read_text())
            self.assertEqual(held["by"], "test-launcher")
            self.assertEqual(stat.S_IMODE((root / "state" / "held.json").stat().st_mode), 0o600)
            doc = h.state_file()
            self.assertEqual((doc["state"], doc["held"], doc["heldBy"], doc["lastExit"]), ("held", True, "test-launcher", 0))

            # RESTART_ON_EXIT is on: a held server is still not started again
            time.sleep(1.2)
            self.assertEqual(len(h.games), 1)

            # a new manager (container restart) keeps it held
            h.stop()
            h.start()
            time.sleep(0.8)
            self.assertEqual(len(h.games), 1)
            st = h.send({"cmd": "state"})
            self.assertEqual(
                set(st), {"ok", "state", "since", "held", "heldBy", "task", "stage", "message", "lastExit"}
            )
            self.assertEqual((st["state"], st["heldBy"]), ("held", "test-launcher"))

            resp = h.send({"cmd": "start", "by": "test-launcher"})
            self.assertTrue(resp["ok"])
            self.assertEqual(resp["state"]["state"], "running")
            self.assertEqual(len(h.games), 2)
            self.assertFalse((root / "state" / "held.json").exists())
            self.assertEqual(h.state_file()["held"], False)
            h.stop()

    def test_stop_without_hold_and_restart_clears_a_hold(self) -> None:
        with tempfile.TemporaryDirectory() as td, quiet():
            root = Path(td)
            h = _Harness(root)
            h.start()
            resp = h.send({"cmd": "stop", "hold": False})
            self.assertEqual(resp["held"], False)
            self.assertFalse((root / "state" / "held.json").exists())
            self.assertEqual(h.send({"cmd": "stop", "hold": "yes"})["ok"], False)

            h.send({"cmd": "stop", "by": "x"})
            self.assertTrue((root / "state" / "held.json").exists())
            self.assertTrue(h.send({"cmd": "restart", "by": "x"})["ok"])
            self.assertFalse((root / "state" / "held.json").exists())
            self.assertTrue(h.mgr is not None and h.mgr.is_running())
            h.stop()

    def test_an_unreadable_hold_still_holds(self) -> None:
        with tempfile.TemporaryDirectory() as td, quiet():
            root = Path(td)
            h = _Harness(root)
            (root / "state" / "held.json").write_text("{not json")
            h.start()
            time.sleep(0.6)
            self.assertEqual(h.games, [])
            self.assertEqual(h.send({"cmd": "state"})["state"], "held")
            h.stop()

    def test_kiln_cmd_stop_and_start_go_through_the_manager(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            env = make_env_for_root(Path(td))
            sent: list[dict[str, Any]] = []

            def fake_send(req: dict[str, Any], **_kw: Any) -> dict[str, Any]:
                sent.append(req)
                return {"ok": True}

            with mock.patch.dict(os.environ, env), mock.patch.object(manager, "send_socket_command", fake_send), quiet():
                self.assertEqual(manager.cli_main(["cmd", "stop"]), 0)
                self.assertEqual(manager.cli_main(["cmd", "start"]), 0)
                self.assertEqual(manager.cli_main(["cmd", "state"]), 0)
            self.assertEqual(sent, [{"cmd": "stop", "by": "kiln-cmd", "hold": True}, {"cmd": "start", "by": "kiln-cmd"}, {"cmd": "state"}])

            # without the manager (no socket): kilnctl stop, as before
            runs: list[list[str]] = []
            with mock.patch.dict(os.environ, env), mock.patch.object(manager, "send_socket_command", lambda *_a, **_k: None), \
                    mock.patch.object(manager.subprocess, "run", lambda cmd, **_k: runs.append(cmd) or subprocess.CompletedProcess(cmd, 0)), quiet():
                self.assertEqual(manager.cli_main(["cmd", "stop"]), 0)
                self.assertEqual(manager.cli_main(["cmd", "start"]), 1)
            self.assertEqual([c[1:] for c in runs], [["stop", "enshrouded"]])


    def test_a_hold_also_stops_the_restart_after_exit_75(self) -> None:
        with tempfile.TemporaryDirectory() as td, quiet():
            root = Path(td)
            h = _Harness(root)
            h.start()
            self.assertTrue(wait_for(lambda: len(h.games) == 1))
            (root / "state" / "held.json").write_text(json.dumps({"by": "test", "at": "now"}))
            h.games[0][2].rc = manager.RESTART_EXIT_CODE
            self.assertTrue(wait_for(lambda: h.send({"cmd": "state"})["state"] == "held"))
            time.sleep(0.3)
            self.assertEqual(len(h.games), 1)
            h.stop()

    def test_a_stop_sent_during_the_initial_update_holds_before_the_game_starts(self) -> None:
        with tempfile.TemporaryDirectory() as td, quiet():
            h = _Harness(Path(td), UPDATE_ON_START="true")
            gate = threading.Event()
            entered = threading.Event()

            def slow_update(**_kw: Any) -> None:
                entered.set()
                gate.wait(10)

            h.update_hook = slow_update
            mgr = h.new_manager()
            h.thread = threading.Thread(target=lambda: h.rc.append(mgr.run_forever()), daemon=True)
            h.thread.start()
            box: list[dict[str, Any]] = []
            try:
                self.assertTrue(entered.wait(5))
                t = threading.Thread(target=lambda: box.append(h.send({"cmd": "stop", "by": "test"}, timeout=20)), daemon=True)
                t.start()
                time.sleep(0.2)
            finally:
                gate.set()
            t.join(10)
            self.assertTrue(box and box[0]["ok"] and box[0]["held"], box)
            self.assertTrue(wait_for(lambda: h.send({"cmd": "state"})["state"] == "held"))
            self.assertEqual(h.games, [])
            h.stop()


def _raw_request(sock: Path, data: bytes) -> dict[str, Any]:
    c = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
    c.settimeout(10)
    try:
        c.connect(str(sock))
        c.sendall(data)
        buf = b""
        while b"\n" not in buf:
            chunk = c.recv(4096)
            if not chunk:
                break
            buf += chunk
    finally:
        c.close()
    return json.loads(buf.decode("utf-8"))


class SocketInputTests(unittest.TestCase):
    def test_bad_input_is_refused_with_why_and_the_manager_keeps_answering(self) -> None:
        with tempfile.TemporaryDirectory() as td, quiet():
            root = Path(td)
            h = _Harness(root)
            h.start()
            sock = root / "state" / "manager.sock"
            self.assertEqual(stat.S_IMODE(sock.stat().st_mode), 0o600)
            for data in (b"not json\n", b"[1, 2]\n", b"\xff\xfe\n", b"x" * 70000):
                resp = _raw_request(sock, data)
                self.assertEqual((resp["ok"], resp["why"]), (False, "invalid"), data[:16])
            self.assertIn("longer than", _raw_request(sock, b"{" * 70000)["error"])
            unknown = h.send({"cmd": "explode"})
            self.assertEqual(unknown["why"], "invalid")
            self.assertTrue(unknown["error"].startswith("unknown command"))  # how the daemon tells an older image
            uploads = root / "state" / "control" / "uploads"
            uploads.mkdir(parents=True)
            for req in (
                {"cmd": "mods_owner", "dest": "../etc/passwd"},
                {"cmd": "mods_owner", "dest": "/etc/passwd"},
                {"cmd": "mods_owner", "dest": "kiln/mods/a\\b.kiln"},
                {"cmd": "config_owner", "file": "kiln/../../x"},
                {"cmd": "mods_change", "action": "remove", "src": "../x.kiln"},
                {"cmd": "mods_change", "action": "put", "name": "x.kiln", "upload": "/etc/passwd"},
                {"cmd": "mods_change", "action": "put", "name": "x.kiln", "upload": str(uploads / ".." / ".." / "held.json")},
                {"cmd": "mods_change", "action": "put_back", "name": "../outside/x.kiln"},
                {"cmd": "mods_change", "action": "enable", "src": ".kiln-removed/x.kiln"},
                {"cmd": "stop", "hold": "yes"},
                {"cmd": "restore", "name": "../../etc/passwd"},
            ):
                resp = h.send(req)
                self.assertEqual((resp["ok"], resp["why"]), (False, "invalid"), req)
            self.assertEqual(h.send({"cmd": "restore", "name": "enshrouded-kiln-20261201T010203Z-gone.tar.zst"})["why"], "not-found")
            self.assertEqual(h.send({"cmd": "state"})["state"], "running")
            self.assertEqual(len(h.games), 1)
            h.stop()


class StateAndCommandTests(unittest.TestCase):
    def test_state_and_the_owner_queries_answer_while_an_update_runs(self) -> None:
        with tempfile.TemporaryDirectory() as td, quiet():
            h = _Harness(Path(td))
            h.start()
            gate = threading.Event()
            entered = threading.Event()

            def slow_update(stage_cb: Callable[..., None] | None = None, **_kw: Any) -> None:
                assert stage_cb is not None
                stage_cb("steamcmd", "downloading the game")
                entered.set()
                gate.wait(10)

            h.update_hook = slow_update
            box: list[dict[str, Any]] = []
            t = threading.Thread(target=lambda: box.append(h.send({"cmd": "update", "by": "test"}, timeout=20)), daemon=True)
            t.start()
            try:
                self.assertTrue(entered.wait(5))
                t0 = time.monotonic()
                st = h.send({"cmd": "state"}, timeout=3)
                self.assertEqual((st["state"], st["task"], st["stage"], st["message"]), ("updating", "update", "steamcmd", "downloading the game"))
                self.assertEqual(h.state_file()["state"], "updating")
                self.assertTrue(h.send({"cmd": "settings_locks"}, timeout=3)["ok"])
                self.assertEqual(h.send({"cmd": "mods_owner", "dest": "kiln/mods/x.kiln"}, timeout=3)["origin"], "server")
                self.assertEqual(h.send({"cmd": "config_owner", "file": "kiln/config/x.toml"}, timeout=3)["origin"], "server")
                self.assertLess(time.monotonic() - t0, 3.0)
            finally:
                gate.set()
                t.join(10)
            self.assertTrue(box and box[0]["ok"])
            self.assertTrue(wait_for(lambda: h.send({"cmd": "state"})["state"] == "running"))
            self.assertIsNone(h.send({"cmd": "state"})["task"])
            h.stop()

    def test_restore_takes_a_safety_backup_stops_restores_and_starts_unless_held(self) -> None:
        with tempfile.TemporaryDirectory() as td, quiet():
            root = Path(td)
            name = "enshrouded-kiln-20261201T010203Z-manual.tar.zst"
            h = _Harness(root)
            (root / "backups" / name).write_bytes(b"archive")
            h.start()
            self.assertTrue(wait_for(lambda: len(h.games) == 1))
            h.events.clear()

            resp = h.send({"cmd": "restore", "name": name, "by": "test"})
            self.assertTrue(resp["ok"], resp)
            self.assertEqual((resp["restored"], resp["started"]), (name, True))
            self.assertEqual(resp["safety"], "enshrouded-kiln-20261214T000000Z-pre-restore.tar.zst")
            self.assertEqual(h.events, ["backup:pre-restore", "game-stop", "restore", "game"])
            self.assertEqual(h.restores, [(root / "backups" / name, False)])

            h.send({"cmd": "stop", "by": "test"})
            resp = h.send({"cmd": "restore", "name": name})
            self.assertEqual((resp["ok"], resp["started"]), (True, False))
            self.assertEqual(len(h.games), 2)

            for bad in ("../etc/passwd", "x.tar.zst", "enshrouded-kiln-20261201T010203Z-gone.tar.zst"):
                self.assertFalse(h.send({"cmd": "restore", "name": bad})["ok"])
            h.stop()

    def test_the_manager_log_file_is_private_and_carries_no_password(self) -> None:
        with tempfile.TemporaryDirectory() as td, quiet():
            root = Path(td)
            h = _Harness(root)
            h.start()
            h.stop()
            log = root / "state" / "logs" / "manager.log"
            text = log.read_text()
            self.assertIn("Starting Enshrouded server", text)
            self.assertIn("Kiln control port", text)
            self.assertNotIn(THROWAWAY_PW, text)
            self.assertEqual(stat.S_IMODE(log.stat().st_mode), 0o600)
        common.set_log_file(None)


class HealthWhileHeldTests(unittest.TestCase):
    def _env(self, root: Path, **extra: str) -> dict[str, str]:
        env = make_env_for_root(root, QUERY_PORT=str(QUERY_PORT), **extra)
        (root / "server" / "enshrouded_server.json").write_text(json.dumps({"name": "S", "queryPort": QUERY_PORT}))
        return env

    def test_held_is_healthy_without_the_game(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            env = self._env(root)
            (root / "state" / "held.json").write_text(json.dumps({"by": "test", "at": "now"}))
            dead = lambda cmd, **_: subprocess.CompletedProcess(cmd, 3, "", "stopped")  # noqa: E731
            ok, detail = healthcheck.check_health(environ=env, runner=dead)
            self.assertTrue(ok, detail)
            self.assertIn("held stopped by test", detail)

            env.update({"KILN_CONTROL": "on", "KILN_CONTROL_PASSWORD": THROWAWAY_PW})
            up = lambda *_a: control.Probe(True, "control port answers (held)", "held", "sha256//x")  # noqa: E731
            down = lambda *_a: control.Probe(False, "control port not answering on 127.0.0.1:25637")  # noqa: E731
            self.assertTrue(healthcheck.check_health(environ=env, runner=dead, control_probe=up)[0])
            ok, detail = healthcheck.check_health(environ=env, runner=dead, control_probe=down)
            self.assertFalse(ok)
            self.assertIn("not answering", detail)

            (root / "state" / "held.json").unlink()
            self.assertFalse(healthcheck.check_health(environ=env, runner=dead, control_probe=up)[0])

    def test_running_needs_the_control_port_when_it_is_on(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            env = self._env(root, KILN_CONTROL="on", KILN_CONTROL_PASSWORD=THROWAWAY_PW)
            alive = lambda cmd, **_: subprocess.CompletedProcess(cmd, 0, "running", "")  # noqa: E731
            a2s = lambda *_a: (True, "S")  # noqa: E731
            seen: list[tuple[Any, ...]] = []

            def up(*a: Any) -> control.Probe:
                seen.append(a)
                return control.Probe(True, "control port answers (running)", "running", "sha256//x")

            ok, detail = healthcheck.check_health(environ=env, runner=alive, udp_querier=a2s, control_probe=up)
            self.assertTrue(ok, detail)
            self.assertIn("control port answers", detail)
            self.assertEqual(seen[0][:2], ("127.0.0.1", QUERY_PORT))
            ok, _ = healthcheck.check_health(
                environ=env, runner=alive, udp_querier=a2s, control_probe=lambda *_a: control.Probe(False, "refused")
            )
            self.assertFalse(ok)

            env["KILN_CONTROL"] = "maybe"
            ok, detail = healthcheck.check_health(environ=env, runner=alive, udp_querier=a2s, control_probe=up)
            self.assertFalse(ok)
            self.assertIn("misconfigured", detail)


if __name__ == "__main__":
    unittest.main()
