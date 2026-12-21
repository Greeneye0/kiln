# SPDX-License-Identifier: MIT
"""Tests for CronSchedule and ServerManager lifecycle, signals, restarts, and control socket."""

from __future__ import annotations

import json
import os
import subprocess
import tempfile
import threading
import time
import unittest
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

import helpers  # noqa: F401
from helpers import make_env_for_root

from kiln_docker import config_sync, manager
from kiln_docker.cron import CronSchedule


class _FakePopenProc:
    def __init__(self, exit_after_rc: int | None = None):
        self.pid = 42424
        self._rc = exit_after_rc
        self._polled_once = False
        self.terminated = False
        self.killed = False

    def poll(self) -> int | None:
        if self._rc is not None:
            return self._rc
        return None

    def set_exit(self, rc: int) -> None:
        self._rc = rc

    def terminate(self) -> None:
        self.terminated = True
        self._rc = 0

    def kill(self) -> None:
        self.killed = True
        self._rc = -9

    def wait(self, timeout: float | None = None) -> int:
        _ = timeout
        return 0 if self._rc is None else self._rc


class CronAndManagerTests(unittest.TestCase):
    def test_cron_schedule_matching_and_errors(self) -> None:
        sched = CronSchedule.parse("0 */4 * * *")
        self.assertTrue(sched.matches(datetime(2026, 12, 9, 4, 0, tzinfo=timezone.utc)))
        self.assertFalse(sched.matches(datetime(2026, 12, 9, 5, 0, tzinfo=timezone.utc)))
        self.assertFalse(sched.matches(datetime(2026, 12, 9, 4, 1, tzinfo=timezone.utc)))

        weekday = CronSchedule.parse("30 5 * * 1-5")
        # 2026-12-09 is Wednesday (cron dow 3); 2026-12-13 is Sunday (cron dow 0, also 7 in parse)
        self.assertTrue(weekday.matches(datetime(2026, 12, 9, 5, 30, tzinfo=timezone.utc)))
        self.assertFalse(weekday.matches(datetime(2026, 12, 13, 5, 30, tzinfo=timezone.utc)))

        sunday = CronSchedule.parse("0 2 * * 7")
        self.assertTrue(sunday.matches(datetime(2026, 12, 13, 2, 0, tzinfo=timezone.utc)))
        self.assertTrue(CronSchedule.parse("@daily").matches(datetime(2026, 12, 9, 0, 0, tzinfo=timezone.utc)))

        with self.assertRaises(ValueError):
            CronSchedule.parse("bad expr")
        with self.assertRaises(ValueError):
            CronSchedule.parse("99 * * * *")

    def test_manager_lifecycle_socket_restart_75_and_sigterm_shutdown(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            env = make_env_for_root(
                root,
                UPDATE_ON_START="false",
                BACKUP_ON_STOP="true",
                BACKUP_ENABLED="true",
                BACKUP_CRON="off",
                BACKUP_COMPRESSION="gzip",
                REQUIRE_NTSYNC="false",
            )
            (root / "server" / "enshrouded_server.exe").write_bytes(b"MZ-stub")
            (root / "server" / "savegame").mkdir(parents=True, exist_ok=True)
            (root / "server" / "savegame" / "world.dat").write_bytes(b"save")

            launches: list[tuple[list[str], dict[str, str]]] = []
            procs: list[_FakePopenProc] = []
            stop_calls: list[list[str]] = []

            def fake_popen(cmd: list[str], env: dict[str, str] | None = None) -> _FakePopenProc:
                proc = _FakePopenProc()
                procs.append(proc)
                launches.append((cmd, dict(env or {})))
                return proc

            def fake_run(cmd: list[str], **_kw: object) -> subprocess.CompletedProcess[str]:
                if len(cmd) >= 2 and cmd[1] == "stop":
                    stop_calls.append(cmd)
                    if procs:
                        procs[-1].set_exit(0)
                return subprocess.CompletedProcess(cmd, 0, "", "")

            mgr = manager.ServerManager(
                environ=env,
                popen_fn=fake_popen,
                run_fn=fake_run,
                ensure_prefix_fn=lambda *_: None,
                preflight_fn=lambda *_: None,
                update_fn=lambda **_: None,
            )

            rc_box: list[int] = []

            def _runner() -> None:
                rc_box.append(mgr.run_forever())

            th = threading.Thread(target=_runner, daemon=True)
            th.start()

            # Wait for initial launch + control socket ready
            sock_path = root / "state" / "manager.sock"
            deadline = time.monotonic() + 5.0
            while (len(launches) < 1 or not sock_path.exists()) and time.monotonic() < deadline:
                time.sleep(0.05)
            self.assertEqual(len(launches), 1)
            self.assertIn("INVOCATION_ID", launches[0][1])

            # Query socket status & manual backup
            status_resp = manager.send_socket_command({"cmd": "status"}, environ=env)
            self.assertEqual(status_resp, {"ok": True, "running": True, "pid": 42424, "instance": "enshrouded"})

            bk_resp = manager.send_socket_command({"cmd": "backup", "reason": "manual"}, environ=env)
            self.assertIsNotNone(bk_resp)
            assert bk_resp is not None
            self.assertTrue(bk_resp["ok"])

            # Simulate Kilnwarden restart (exit 75) -> supervisor relaunches cleanly
            procs[0].set_exit(75)
            deadline = time.monotonic() + 5.0
            while len(launches) < 2 and time.monotonic() < deadline:
                time.sleep(0.05)
            self.assertEqual(len(launches), 2)

            # Request graceful shutdown -> calls kilnctl stop and creates shutdown backup
            mgr.request_stop()
            th.join(timeout=5.0)
            self.assertFalse(th.is_alive())
            self.assertEqual(rc_box, [0])
            self.assertEqual(len(stop_calls), 1)

            reasons = sorted(
                json.loads(p.read_text())["reason"] for p in (root / "backups").glob("*.manifest.json")
            )
            self.assertEqual(reasons, ["manual", "shutdown"])

    def test_manager_halts_on_refusal_exit_code_2(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            env = make_env_for_root(
                root,
                UPDATE_ON_START="false",
                BACKUP_ON_STOP="false",
                BACKUP_CRON="off",
                REQUIRE_NTSYNC="false",
            )
            (root / "server" / "enshrouded_server.exe").write_bytes(b"MZ-stub")
            launch_count = 0

            def fake_popen(cmd: list[str], env: dict[str, str] | None = None) -> _FakePopenProc:
                nonlocal launch_count
                _ = cmd, env
                launch_count += 1
                return _FakePopenProc(exit_after_rc=2)

            mgr = manager.ServerManager(
                environ=env,
                popen_fn=fake_popen,
                run_fn=lambda cmd, **_: subprocess.CompletedProcess(cmd, 0, "", ""),
                ensure_prefix_fn=lambda *_: None,
                preflight_fn=lambda *_: None,
                enable_socket=False,
            )
            rc = mgr.run_forever()
            self.assertEqual(rc, 2)
            self.assertEqual(launch_count, 1)

    def test_manager_external_orchestrator_mode_auto_restart_and_restart_on_exit_false(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            (root / "server").mkdir(parents=True, exist_ok=True)
            (root / "server" / "enshrouded_server.exe").write_bytes(b"MZ-stub")

            # Clean exit 0 exits container cleanly with 0 (and exit 75 still restarts in-container)
            env_zero = make_env_for_root(
                root,
                UPDATE_ON_START="false",
                BACKUP_ON_STOP="false",
                BACKUP_CRON="off",
                REQUIRE_NTSYNC="false",
                AUTO_RESTART="false",
                RESTART_ON_EXIT="false",
            )
            exit_seq = [75, 0]
            launches_zero = 0

            def fake_popen_zero(_cmd: list[str], env: dict[str, str] | None = None) -> _FakePopenProc:
                nonlocal launches_zero
                _ = env
                rc_val = exit_seq[launches_zero]
                launches_zero += 1
                return _FakePopenProc(exit_after_rc=rc_val)

            mgr_zero = manager.ServerManager(
                environ=env_zero,
                popen_fn=fake_popen_zero,
                run_fn=lambda cmd, **_: subprocess.CompletedProcess(cmd, 0, "", ""),
                ensure_prefix_fn=lambda *_: None,
                preflight_fn=lambda *_: None,
                enable_socket=False,
            )
            self.assertEqual(mgr_zero.run_forever(), 0)
            self.assertEqual(launches_zero, 2)

            # Unexpected crash (rc=42) exits immediately with 42 when AUTO_RESTART=false
            launches_crash = 0

            def fake_popen_crash(_cmd: list[str], env: dict[str, str] | None = None) -> _FakePopenProc:
                nonlocal launches_crash
                _ = env
                launches_crash += 1
                return _FakePopenProc(exit_after_rc=42)

            mgr_crash = manager.ServerManager(
                environ=env_zero,
                popen_fn=fake_popen_crash,
                run_fn=lambda cmd, **_: subprocess.CompletedProcess(cmd, 0, "", ""),
                ensure_prefix_fn=lambda *_: None,
                preflight_fn=lambda *_: None,
                enable_socket=False,
            )
            self.assertEqual(mgr_crash.run_forever(), 42)
            self.assertEqual(launches_crash, 1)

    def test_bootstrap_writes_instance_toml_before_update_runs(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            env = make_env_for_root(
                root,
                UPDATE_ON_START="true",
                BACKUP_ON_STOP="false",
                BACKUP_CRON="off",
                REQUIRE_NTSYNC="false",
                QUERY_PORT="16000",
            )
            (root / "server" / "enshrouded_server.exe").write_bytes(b"MZ-stub")
            seen: dict[str, Any] = {}

            def fake_update(**_kw: object) -> None:
                toml_p = config_sync.instance_toml_path(env)
                seen["toml_exists"] = toml_p.is_file()
                seen["toml_text"] = toml_p.read_text() if toml_p.is_file() else ""
                seen["server_json_exists"] = (root / "server" / "enshrouded_server.json").is_file()

            mgr = manager.ServerManager(
                environ=env,
                popen_fn=lambda *_a, **_kw: _FakePopenProc(exit_after_rc=2),
                run_fn=lambda cmd, **_: subprocess.CompletedProcess(cmd, 0, "", ""),
                ensure_prefix_fn=lambda *_: None,
                preflight_fn=lambda *_: None,
                update_fn=fake_update,
                enable_socket=False,
            )
            rc = mgr.run_forever()
            self.assertEqual(rc, 2)
            self.assertTrue(seen["toml_exists"])
            self.assertTrue(seen["server_json_exists"])
            self.assertIn("query_port = 16000", seen["toml_text"])

    def test_update_on_start_off_still_installs_a_half_installed_kiln_again(self) -> None:
        """UPDATE_ON_START=false: no update at the container's start. A Kiln an install left half installed
        (kiln/.install.changing) is installed again at its own version (the updater's repair_only): `kilnctl run` refuses
        that folder, so without it the container halted at every start."""
        for marked in (False, True):
            with self.subTest(marked=marked), tempfile.TemporaryDirectory() as td:
                root = Path(td)
                env = make_env_for_root(
                    root,
                    UPDATE_ON_START="false",
                    BACKUP_ON_STOP="false",
                    BACKUP_CRON="off",
                    REQUIRE_NTSYNC="false",
                )
                (root / "server" / "enshrouded_server.exe").write_bytes(b"MZ-stub")
                if marked:
                    (root / "server" / "kiln").mkdir(parents=True, exist_ok=True)
                    (root / "server" / "kiln" / ".install.changing").write_text(json.dumps({"receipt": None}))
                calls: list[dict[str, Any]] = []
                mgr = manager.ServerManager(
                    environ=env,
                    popen_fn=lambda *_a, **_kw: _FakePopenProc(exit_after_rc=2),
                    run_fn=lambda cmd, **_: subprocess.CompletedProcess(cmd, 0, "", ""),
                    ensure_prefix_fn=lambda *_: None,
                    preflight_fn=lambda *_: None,
                    update_fn=lambda **kw: calls.append(kw),
                    enable_socket=False,
                )
                self.assertEqual(mgr.run_forever(), 2)
                self.assertEqual([c.get("repair_only") for c in calls], [True] if marked else [])

    def test_reap_zombies_preserves_protected_child_exit_status(self) -> None:
        # Ensure waiting for other children with waitpid(-1) never steals self.proc's refusal exit code
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            env = make_env_for_root(
                root,
                UPDATE_ON_START="false",
                BACKUP_ON_STOP="false",
                BACKUP_CRON="off",
                REQUIRE_NTSYNC="false",
                RESTART_ON_EXIT="true",
            )
            (root / "server" / "enshrouded_server.exe").write_bytes(b"MZ-stub")
            orphan = subprocess.Popen(["/bin/sh", "-c", "exit 0"])
            orphan.wait(timeout=5)
            # Trigger real child exit code 2 and verify _reap_zombies captures it without turning into 0
            target = subprocess.Popen(["/bin/sh", "-c", "exit 2"])
            stat_path = Path(f"/proc/{target.pid}/stat")
            wait_dl = time.monotonic() + 5.0
            while time.monotonic() < wait_dl:
                if stat_path.is_file() and ") Z " in stat_path.read_text(encoding="utf-8", errors="replace"):
                    break
                time.sleep(0.02)
            reaped_rc = manager._reap_zombies(target.pid)
            target.returncode = reaped_rc
            self.assertEqual(reaped_rc, 2)

            mgr = manager.ServerManager(
                environ=env,
                popen_fn=lambda *_a, **_kw: subprocess.Popen(["/bin/sh", "-c", "exit 2"]),
                run_fn=lambda cmd, **_: subprocess.CompletedProcess(cmd, 0, "", ""),
                ensure_prefix_fn=lambda *_: None,
                preflight_fn=lambda *_: None,
                update_fn=lambda **_: None,
                enable_socket=False,
            )
            self.assertEqual(mgr.run_forever(), 2)

    def test_default_ensure_prefix_sets_graphics_null(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            prefix = root / "prefix"
            prefix.mkdir(parents=True)
            (prefix / "drive_c" / "windows" / "system32").mkdir(parents=True)
            (prefix / "system.reg").write_text("WINE REGISTRY Version 2\n")
            (prefix / "user.reg").write_text("WINE REGISTRY Version 2\n")

            fake_bin = root / "wine-bin"
            fake_bin.mkdir()
            calls_log = root / "wine_calls.log"
            fake_wine = fake_bin / "wine"
            fake_wine.write_text(
                f"#!/bin/sh\n"
                f"printf '%s|%s|%s|%s\\n' \"$DISPLAY\" \"$WAYLAND_DISPLAY\" \"$PROTON_DISABLE_LSTEAMCLIENT\" \"$*\" >> {json.dumps(str(calls_log))}\n"
                f"if [ \"$1\" = \"reg\" ] && [ \"$3\" = \"HKCU\\\\Software\\\\Wine\\\\Drivers\" ]; then\n"
                f"  printf '\\n[Software\\\\\\\\Wine\\\\\\\\Drivers]\\n\"Graphics\"=\"null\"\\n' >> {json.dumps(str(prefix / 'user.reg'))}\n"
                f"elif [ \"$1\" = \"reg\" ] && [ \"$5\" = \"SteamClientDll64\" ]; then\n"
                f"  esc=$(printf '%s' \"$7\" | sed 's/\\\\/\\\\\\\\/g')\n"
                f"  printf '\\n[Software\\\\\\\\Valve\\\\\\\\Steam\\\\\\\\ActiveProcess]\\n\"SteamClientDll64\"=\"%s\"\\n' \"$esc\" >> {json.dumps(str(prefix / 'user.reg'))}\n"
                f"fi\n"
            )
            fake_wine.chmod(0o755)
            fake_srv = fake_bin / "wineserver"
            fake_srv.write_text("#!/bin/sh\nexit 0\n")
            fake_srv.chmod(0o755)

            server_dir = root / "server"
            self.assertFalse(manager.is_prefix_ready(prefix, server_dir))
            manager.default_ensure_prefix(
                prefix,
                {
                    "SERVER_DIR": str(server_dir),
                    "WINE_SPEC": str(fake_wine),
                    "DISPLAY": ":99",
                    "WAYLAND_DISPLAY": "wayland-0",
                },
            )
            self.assertTrue(manager.is_prefix_ready(prefix, server_dir))
            logged = calls_log.read_text()
            self.assertIn("reg add HKCU\\Software\\Wine\\Drivers /v Graphics /d null /f", logged)
            self.assertIn("SteamClientDll64", logged)
            self.assertIn("|kiln-no-display|1|", logged)

    def test_healthcheck_stays_starting_during_initial_maintenance_and_healthy_during_midrun_update(self) -> None:
        from kiln_docker import healthcheck
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            env = make_env_for_root(root)
            state_dir = root / "state"
            lock_path = state_dir / "maintenance.lock"
            lock_path.write_text(json.dumps({"pid": os.getpid(), "reason": "initial-update"}))
            ok, detail = healthcheck.check_health(environ=env)
            self.assertFalse(ok)
            self.assertIn("starting", detail)

            lock_path.write_text(json.dumps({"pid": os.getpid(), "reason": "update"}))
            ok2, detail2 = healthcheck.check_health(environ=env)
            self.assertTrue(ok2)
            self.assertIn("maintenance active", detail2)

    def test_write_kilnctl_instance_disables_lsteamclient(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            env = make_env_for_root(Path(td))
            toml_path = config_sync.write_kilnctl_instance(15637, environ=env, ntsync_dev=Path("/nonexistent"))
            txt = toml_path.read_text(encoding="utf-8")
            self.assertIn('PROTON_DISABLE_LSTEAMCLIENT = "1"', txt)

    def test_cli_env_rebases_xdg_dirs_when_state_dir_overridden(self) -> None:
        cli_env = Path(__file__).resolve().parent.parent / "scripts" / "_cli_env.sh"
        with tempfile.TemporaryDirectory() as td:
            custom_data = str(Path(td) / "custom-data")
            res = subprocess.run(
                [
                    "bash",
                    "-c",
                    f'source {json.dumps(str(cli_env))}; printf "%s|%s|%s|%s\\n" "$XDG_CONFIG_HOME" "$XDG_DATA_HOME" "$XDG_CACHE_HOME" "$XDG_STATE_HOME"',
                ],
                env={
                    "PATH": "/usr/bin:/bin",
                    "DATA_DIR": custom_data,
                    "XDG_CONFIG_HOME": "/data/state/xdg/config",
                    "XDG_DATA_HOME": "/data/state/xdg/data",
                    "XDG_CACHE_HOME": "/data/state/xdg/cache",
                    "XDG_STATE_HOME": "/data/state/xdg/state",
                },
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertEqual(res.returncode, 0, res.stderr)
            self.assertEqual(
                res.stdout.strip(),
                f"{custom_data}/state/xdg/config|{custom_data}/state/xdg/data|{custom_data}/state/xdg/cache|{custom_data}/state/xdg/state",
            )

    def test_backup_cli_flags_offline_list_restore_and_reason(self) -> None:
        from unittest import mock

        seen_backup_args: list[list[str]] = []
        seen_sock_cmds: list[dict[str, Any]] = []

        def fake_backup_main(argv: list[str] | None = None) -> int:
            seen_backup_args.append(list(argv or []))
            return 0

        def fake_send_sock(cmd: dict[str, Any]) -> dict[str, Any] | None:
            seen_sock_cmds.append(dict(cmd))
            return {"ok": True}

        with mock.patch.object(manager, "backup_main", side_effect=fake_backup_main), mock.patch.object(
            manager, "send_socket_command", side_effect=fake_send_sock
        ):
            self.assertEqual(manager.cli_main(["backup", "--offline", "restore", "/data/backups/a.tar.zst"]), 0)
            self.assertEqual(manager.cli_main(["backup", "--list"]), 0)
            self.assertEqual(manager.cli_main(["backup", "create", "--reason", "live-smoke"]), 0)
            self.assertEqual(manager.cli_main(["backup", "--offline", "create", "--reason", "pre-edit"]), 0)

        self.assertEqual(
            seen_backup_args,
            [
                ["restore", "/data/backups/a.tar.zst"],
                ["list"],
                ["create", "--reason", "pre-edit"],
            ],
        )
        self.assertEqual(seen_sock_cmds, [{"cmd": "backup", "reason": "live-smoke"}])


if __name__ == "__main__":
    unittest.main()
