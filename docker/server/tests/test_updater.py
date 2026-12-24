# SPDX-License-Identifier: MIT
"""Tests for coordinated Kiln + SteamCMD updater and build-support gating."""

from __future__ import annotations

import hashlib
import http.server
import json
import os
import shutil
import subprocess
import tempfile
import threading
import unittest
import zipfile
from pathlib import Path
from unittest import mock

import helpers  # noqa: F401
from helpers import make_env_for_root, make_runtime_zip

from kiln_docker import config_sync, updater


SAMPLE_APPINFO = """
\x1b[0mRedirecting stderr to '/tmp/stderr.txt'
"2278520"
{
\t"common"
\t{
\t\t"name"\t\t"Enshrouded Dedicated Server"
\t}
\t"depots"
\t{
\t\t"branches"
\t\t{
\t\t\t"public"
\t\t\t{
\t\t\t\t"buildid"\t\t"23456789"
\t\t\t\t"timeupdated"\t\t"1796800000"
\t\t\t}
\t\t\t"staging"
\t\t\t{
\t\t\t\t"buildid"\t\t"23459999"
\t\t\t}
\t\t}
\t}
}
"""


class UpdaterTests(unittest.TestCase):
    def test_parse_steam_appinfo_public_buildid(self) -> None:
        self.assertEqual(updater.parse_steam_appinfo_public_buildid(SAMPLE_APPINFO), "23456789")
        self.assertIsNone(updater.parse_steam_appinfo_public_buildid("no app info here"))
        self.assertIsNone(updater.parse_steam_appinfo_public_buildid('"2278520" { "depots" {} }'))

    def test_supported_builds_from_packs_index_respects_range_and_withdrawn(self) -> None:
        packs_index = {
            "format": 1,
            "packs": [
                {
                    "id": "good-pack",
                    "kiln": {"min": "0.2.0-dev.32.30", "max": "0.2.0-dev.32.99"},
                    "withdrawn": False,
                    "builds": [
                        {"side": "server", "steam_build": "23456789", "sha256": "a" * 64},
                        {"side": "client", "steam_build": "99999999", "sha256": "b" * 64},
                    ],
                },
                {
                    "id": "withdrawn-pack",
                    "kiln": {"min": "0.2.0-dev.32.30", "max": "0.2.0-dev.32.99"},
                    "withdrawn": True,
                    "builds": [{"side": "server", "steam_build": "88888888", "sha256": "c" * 64}],
                },
                {
                    "id": "old-pack",
                    "kiln": {"min": "0.2.0-dev.31.0", "max": "0.2.0-dev.31.99"},
                    "withdrawn": False,
                    "builds": [{"side": "server", "steam_build": "77777777", "sha256": "d" * 64}],
                },
            ],
        }
        builds = updater.supported_builds_from_packs_index(packs_index, "0.2.0-dev.32.33+beta.1")
        self.assertEqual(builds, {"23456789"})

    def test_evaluate_update_plan_decision_matrix(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            env = make_env_for_root(root)
            server_dir = root / "server"
            state_dir = root / "state"
            bundle = make_runtime_zip(root / "runtime.zip", "0.2.0-dev.32.33", ["11111111"])
            packs = {
                "format": 1,
                "packs": [
                    {
                        "id": "p1",
                        "kiln": {"min": "0.2.0-dev.32.30", "max": "0.2.0-dev.32.99"},
                        "withdrawn": False,
                        "builds": [{"side": "server", "steam_build": "22222222"}],
                    }
                ],
            }

            # 1. Fresh install proceeds even when remote build is unverified
            plan_fresh = updater.evaluate_update_plan(
                server_dir, state_dir, "33333333", "0.2.0-dev.32.33", "dev.32.33", bundle, packs, env
            )
            self.assertEqual(plan_fresh.game_update_action, "fresh_install")
            self.assertFalse(plan_fresh.game_build_supported)

            # Seed existing server build 11111111 + Kiln 0.2.0-dev.32.32
            (server_dir / "enshrouded_server.exe").write_bytes(b"MZ-old")
            (server_dir / "dinput8.dll").write_bytes(b"stub")
            (server_dir / "steamapps").mkdir(parents=True, exist_ok=True)
            (server_dir / "steamapps" / "appmanifest_2278520.acf").write_text('"buildid" "11111111"\n')
            (server_dir / "kiln").mkdir(parents=True, exist_ok=True)
            (server_dir / "kiln" / ".install.json").write_text(json.dumps({"runtime": {"version": "0.2.0-dev.32.32"}}))

            # 2. Same game build, newer Kiln -> Kiln-only update
            plan_kiln_only = updater.evaluate_update_plan(
                server_dir, state_dir, "11111111", "0.2.0-dev.32.33", "dev.32.33", bundle, packs, env
            )
            self.assertEqual(plan_kiln_only.game_update_action, "none")
            self.assertTrue(plan_kiln_only.kiln_needs_update)

            # 3. Supported new Steam build (in packs index) -> coordinated update
            plan_supported = updater.evaluate_update_plan(
                server_dir, state_dir, "22222222", "0.2.0-dev.32.33", "dev.32.33", bundle, packs, env
            )
            self.assertEqual(plan_supported.game_update_action, "update")
            self.assertTrue(plan_supported.game_build_supported)

            # 4. Unsupported new Steam build with hold=true -> held
            plan_held = updater.evaluate_update_plan(
                server_dir, state_dir, "99999999", "0.2.0-dev.32.33", "dev.32.33", bundle, packs, env
            )
            self.assertEqual(plan_held.game_update_action, "held")
            self.assertFalse(plan_held.game_build_supported)
            self.assertIn("HOLDING", plan_held.notes[0])
            self.assertIn("99999999", plan_held.notes[0])

            # 5. Unsupported new build with hold=false or ALLOW_UNVERIFIED_GAME_BUILD=true -> forced
            env_no_hold = {**env, "KILN_HOLD_UNSUPPORTED_GAME_UPDATE": "false"}
            plan_unheld = updater.evaluate_update_plan(
                server_dir, state_dir, "99999999", "0.2.0-dev.32.33", "dev.32.33", bundle, packs, env_no_hold
            )
            self.assertEqual(plan_unheld.game_update_action, "forced")

            env_override = {**env, "ALLOW_UNVERIFIED_GAME_BUILD": "true"}
            plan_forced = updater.evaluate_update_plan(
                server_dir, state_dir, "99999999", "0.2.0-dev.32.33", "dev.32.33", bundle, packs, env_override
            )
            self.assertEqual(plan_forced.game_update_action, "forced")

            # 6. Offline / missing remote build -> offline_skip
            plan_offline = updater.evaluate_update_plan(
                server_dir, state_dir, None, None, None, None, None, env
            )
            self.assertEqual(plan_offline.game_update_action, "offline_skip")

    def test_a_half_installed_kiln_is_installed_again(self) -> None:
        """An install stopped in the server folder and could not put every file back, or the container stopped while it
        ran (kiln/.install.changing names the receipt as it was, kiln_manage::install::half_refusal): `kilnctl run`
        refuses to start that folder, so the update cycle installs Kiln again even when the version is already the
        target's. A receipt written since is an install that went through."""
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            env = make_env_for_root(root)
            server_dir = root / "server"
            state_dir = root / "state"
            bundle = make_runtime_zip(root / "runtime.zip", "0.2.0-dev.32.33", ["11111111"])
            (server_dir / "enshrouded_server.exe").write_bytes(b"MZ")
            (server_dir / "dinput8.dll").write_bytes(b"stub")
            (server_dir / "steamapps").mkdir(parents=True, exist_ok=True)
            (server_dir / "steamapps" / "appmanifest_2278520.acf").write_text('"buildid" "11111111"\n')
            (server_dir / "kiln").mkdir(parents=True, exist_ok=True)
            receipt = server_dir / "kiln" / ".install.json"
            receipt.write_text(json.dumps({"runtime": {"version": "0.2.0-dev.32.33"}}))
            mark = server_dir / "kiln" / ".install.changing"

            def plan():
                return updater.evaluate_update_plan(server_dir, state_dir, "11111111", "0.2.0-dev.32.33", "dev.32.33", bundle, None, env)

            self.assertFalse(plan().kiln_needs_update, "the same version, nothing stopped")
            # the install began over this receipt and did not end
            mark.write_text(json.dumps({"receipt": hashlib.sha256(receipt.read_bytes()).hexdigest()}))
            half = plan()
            self.assertTrue(half.kiln_needs_update, "a half-installed Kiln of the target's version")
            self.assertTrue(any("partly installed" in n for n in half.notes), half.notes)
            # a first install that stopped (no receipt then), and a mark nobody can read
            mark.write_text(json.dumps({"receipt": None}))
            receipt.unlink()
            self.assertTrue(plan().kiln_needs_update)
            receipt.write_text(json.dumps({"runtime": {"version": "0.2.0-dev.32.33"}}))
            mark.write_text("{")
            self.assertTrue(plan().kiln_needs_update)
            # an install went through since: the receipt it wrote is another
            mark.write_text(json.dumps({"receipt": "0" * 64}))
            self.assertFalse(plan().kiln_needs_update)
            self.assertEqual(updater.kiln_half_installed(server_dir), False)

    def test_a_bundle_is_found_by_its_whole_version(self) -> None:
        """find_local_bundle matched a version by substring and fell back to the first name in reverse name order:
        0.2.0-dev.33.2 found the 33.22 bundle, and without a version 33.9 came before 33.22."""
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            state_dir = root / "state"
            bundles = state_dir / "kiln" / "bundles"
            for v in ("0.2.0-dev.33.22", "0.2.0-dev.33.9", "0.2.0-dev.33.2"):
                make_runtime_zip(bundles / f"kiln-runtime-{v}.zip", v, ["11111111"])

            def find(version: str | None, **kw: object) -> str | None:
                found = updater.find_local_bundle(version, state_dir, baked_dir=root / "baked", **kw)
                return found.name if found else None

            self.assertEqual(find("0.2.0-dev.33.2"), "kiln-runtime-0.2.0-dev.33.2.zip")
            self.assertEqual(find("0.2.0-dev.33.22+beta.1"), "kiln-runtime-0.2.0-dev.33.22.zip")
            self.assertIsNone(find("0.2.0-dev.33.3", allow_fallback=False))
            self.assertEqual(find(None), "kiln-runtime-0.2.0-dev.33.22.zip", "the newest version, not the last name")

    def _half_installed(self, root: Path, versions: tuple[str, ...]) -> tuple[dict[str, str], Path, Path]:
        """A server folder whose install of Kiln stopped over a 0.2.0-dev.33.22 receipt, with these bundles staged."""
        env = make_env_for_root(root)
        server_dir = root / "server"
        state_dir = root / "state"
        (server_dir / "enshrouded_server.exe").write_bytes(b"MZ")
        (server_dir / "dinput8.dll").write_bytes(b"dll")
        (server_dir / "steamapps").mkdir(parents=True, exist_ok=True)
        (server_dir / "steamapps" / "appmanifest_2278520.acf").write_text('"buildid" "11111111"\n')
        (server_dir / "savegame").mkdir(parents=True, exist_ok=True)
        (server_dir / "savegame" / "world.dat").write_bytes(b"save")
        (server_dir / "kiln").mkdir(parents=True, exist_ok=True)
        receipt = server_dir / "kiln" / ".install.json"
        receipt.write_text(json.dumps({"runtime": {"version": "0.2.0-dev.33.22"}}))
        (server_dir / "kiln" / ".install.changing").write_text(
            json.dumps({"receipt": hashlib.sha256(receipt.read_bytes()).hexdigest()}))
        for v in versions:
            make_runtime_zip(state_dir / "kiln" / "bundles" / f"kiln-runtime-{v}.zip", v, ["11111111"])
        kctl = state_dir / "kiln" / "bin" / "kilnctl"
        kctl.parent.mkdir(parents=True, exist_ok=True)
        kctl.write_text("#!/bin/sh\nexit 0\n")
        kctl.chmod(0o755)
        return env, server_dir, state_dir

    def test_offline_a_half_installed_kiln_is_installed_again_at_its_own_version(self) -> None:
        """No release to go by (the feed cannot be reached): a half-installed Kiln was installed again from the first
        bundle in reverse name order, 33.9 over a world that ran 33.22. It goes back to the receipt's version (what the
        launcher's Repair installs), else a newer one, never an older one; with no receipt, the newest version."""
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            env, server_dir, state_dir = self._half_installed(root, ("0.2.0-dev.33.9", "0.2.0-dev.33.22", "0.2.0-dev.33.2"))
            bundles = state_dir / "kiln" / "bundles"
            deployed: list[str] = []

            def run() -> updater.UpdatePlan:
                deployed.clear()
                with mock.patch.object(updater, "resolve_target_kiln_release", return_value=(None, None)), \
                     mock.patch.object(updater, "fetch_packs_index", return_value=None), \
                     mock.patch.object(updater, "query_remote_steam_buildid", return_value=None), \
                     mock.patch.object(updater, "deploy_kiln_bundle",
                                       side_effect=lambda **kw: deployed.append(Path(str(kw["bundle_path"])).name)), \
                     mock.patch.object(updater, "sync_build_packs", side_effect=lambda *_: None):
                    return updater.apply_coordinated_update(environ=env)

            self.assertTrue(run().kiln_needs_update)
            self.assertEqual(deployed, ["kiln-runtime-0.2.0-dev.33.22.zip"])
            # only older versions at hand: nothing is installed (kilnctl run keeps refusing and says how to install)
            (bundles / "kiln-runtime-0.2.0-dev.33.22.zip").unlink()
            run()
            self.assertEqual(deployed, [])
            make_runtime_zip(bundles / "kiln-runtime-0.2.0-dev.33.23.zip", "0.2.0-dev.33.23", ["11111111"])
            run()
            self.assertEqual(deployed, ["kiln-runtime-0.2.0-dev.33.23.zip"])
            # a first install that stopped (no receipt then): the newest version
            (server_dir / "kiln" / ".install.json").unlink()
            (server_dir / "kiln" / ".install.changing").write_text(json.dumps({"receipt": None}))
            (bundles / "kiln-runtime-0.2.0-dev.33.23.zip").unlink()
            run()
            self.assertEqual(deployed, ["kiln-runtime-0.2.0-dev.33.9.zip"])
            self.assertEqual((server_dir / "savegame" / "world.dat").read_bytes(), b"save")

    def test_a_half_installed_kiln_newer_than_the_release_is_not_replaced_by_the_older_release(self) -> None:
        """The channel's release is older than the half-installed Kiln (a newer one installed from elsewhere, or another
        channel): the reinstall a half-installed Kiln forces took the older release over a world that ran the newer one.
        It goes back to its own version; a pinned KILN_VERSION stays the user's choice."""
        for pinned in (False, True):
            with self.subTest(pinned=pinned), tempfile.TemporaryDirectory() as td:
                root = Path(td)
                env, _server, _state = self._half_installed(root, ("0.2.0-dev.33.21", "0.2.0-dev.33.22"))
                if pinned:
                    env["KILN_VERSION"] = "0.2.0-dev.33.21"
                deployed: list[str] = []
                with mock.patch.object(updater, "resolve_target_kiln_release", return_value=("0.2.0-dev.33.21", "0.2.0-dev.33.21")), \
                     mock.patch.object(updater, "fetch_and_stage_kiln_release", side_effect=RuntimeError("no download here")), \
                     mock.patch.object(updater, "fetch_packs_index", return_value=None), \
                     mock.patch.object(updater, "query_remote_steam_buildid", return_value="11111111"), \
                     mock.patch.object(updater, "deploy_kiln_bundle",
                                       side_effect=lambda **kw: deployed.append(Path(str(kw["bundle_path"])).name)), \
                     mock.patch.object(updater, "sync_build_packs", side_effect=lambda *_: None):
                    updater.apply_coordinated_update(environ=env)
                self.assertEqual(deployed, ["kiln-runtime-0.2.0-dev.33.21.zip" if pinned else "kiln-runtime-0.2.0-dev.33.22.zip"])

    def test_a_repair_alone_installs_the_same_version_without_the_feed_or_steam(self) -> None:
        """UPDATE_ON_START=false (the manager's repair_only): the versions stay. Kiln is installed again at the receipt's
        version from the bundles at hand; the feed, the packs index and Steam are not asked and the game is not updated."""
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            env, server_dir, _state = self._half_installed(root, ("0.2.0-dev.33.9", "0.2.0-dev.33.22", "0.2.0-dev.33.23"))
            deployed: list[str] = []
            asked = AssertionError("asked the network in a repair")
            with mock.patch.object(updater, "resolve_target_kiln_release", side_effect=asked), \
                 mock.patch.object(updater, "fetch_packs_index", side_effect=asked), \
                 mock.patch.object(updater, "query_remote_steam_buildid", side_effect=asked), \
                 mock.patch.object(updater, "fetch_and_stage_kiln_release", side_effect=asked), \
                 mock.patch.object(updater, "run_steamcmd_app_update", side_effect=asked), \
                 mock.patch.object(updater, "deploy_kiln_bundle",
                                   side_effect=lambda **kw: deployed.append(Path(str(kw["bundle_path"])).name)), \
                 mock.patch.object(updater, "sync_build_packs", side_effect=lambda *_: None):
                plan = updater.apply_coordinated_update(environ=env, repair_only=True)
            self.assertEqual(deployed, ["kiln-runtime-0.2.0-dev.33.22.zip"])
            self.assertEqual(plan.game_update_action, "offline_skip")
            self.assertEqual((server_dir / "savegame" / "world.dat").read_bytes(), b"save")

    def test_apply_coordinated_update_holds_game_and_deploys_kiln_only(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            env = make_env_for_root(root)
            server_dir = root / "server"
            state_dir = root / "state"
            (server_dir / "enshrouded_server.exe").write_bytes(b"MZ-111")
            (server_dir / "savegame").mkdir(parents=True, exist_ok=True)
            (server_dir / "savegame" / "world.dat").write_bytes(b"save")
            (server_dir / "dinput8.dll").write_bytes(b"old-dll")
            (server_dir / "steamapps").mkdir(parents=True, exist_ok=True)
            (server_dir / "steamapps" / "appmanifest_2278520.acf").write_text('"buildid" "11111111"\n')
            (server_dir / "kiln").mkdir(parents=True, exist_ok=True)
            (server_dir / "kiln" / ".install.json").write_text(json.dumps({"runtime": {"version": "0.2.0-dev.32.32"}}))

            bundle = make_runtime_zip(
                state_dir / "kiln" / "bundles" / "kiln-runtime-0.2.0-dev.32.33.zip",
                "0.2.0-dev.32.33",
                ["11111111"],
            )
            fake_kctl = state_dir / "kiln" / "bin" / "kilnctl"
            fake_kctl.parent.mkdir(parents=True, exist_ok=True)
            fake_kctl.write_text("#!/bin/sh\nexit 0\n")
            fake_kctl.chmod(0o755)

            events: list[str] = []

            def fake_deploy(**kwargs: object) -> None:
                events.append(f"deploy:{Path(str(kwargs['bundle_path'])).name}")

            def fake_steam_update(*_a: object, **_kw: object) -> None:
                events.append("steam_update")

            with mock.patch.object(updater, "resolve_target_kiln_release", return_value=("0.2.0-dev.32.33", "dev.32.33")), \
                 mock.patch.object(updater, "fetch_packs_index", return_value={"format": 1, "packs": []}), \
                 mock.patch.object(updater, "query_remote_steam_buildid", return_value="99999999"), \
                 mock.patch.object(updater, "run_steamcmd_app_update", side_effect=fake_steam_update), \
                 mock.patch.object(updater, "deploy_kiln_bundle", side_effect=fake_deploy), \
                 mock.patch.object(updater, "sync_build_packs", side_effect=lambda *_: events.append("build_packs")):
                plan = updater.apply_coordinated_update(
                    environ=env,
                    is_running_cb=lambda: True,
                    stop_server_cb=lambda: events.append("stop"),
                    start_server_cb=lambda: events.append("start"),
                )

            self.assertEqual(plan.game_update_action, "held")
            self.assertNotIn("steam_update", events)
            self.assertEqual(events, ["stop", f"deploy:{bundle.name}", "build_packs", "start"])
            # Pre-update backup ran before Kiln deploy
            manifests = list((root / "backups").glob("*.manifest.json"))
            self.assertEqual(len(manifests), 1)
            self.assertEqual(json.loads(manifests[0].read_text())["reason"], "pre-update")

    def test_a_failed_update_starts_the_server_it_stopped_again_and_still_fails(self) -> None:
        # control port end to end (lane E): a deploy that failed left the server it had stopped down, and said nothing
        # (running, the start after it fails too): that failure is logged, and the update's own error still stands
        for running, start_fails in ((True, False), (False, False), (True, True)):
            with self.subTest(running=running, start_fails=start_fails), tempfile.TemporaryDirectory() as td:
                root = Path(td)
                env = make_env_for_root(root)
                server_dir = root / "server"
                state_dir = root / "state"
                (server_dir / "enshrouded_server.exe").write_bytes(b"MZ-111")
                (server_dir / "savegame").mkdir(parents=True, exist_ok=True)
                (server_dir / "savegame" / "world.dat").write_bytes(b"save")
                (server_dir / "steamapps").mkdir(parents=True, exist_ok=True)
                (server_dir / "steamapps" / "appmanifest_2278520.acf").write_text('"buildid" "11111111"\n')
                (server_dir / "kiln").mkdir(parents=True, exist_ok=True)
                (server_dir / "kiln" / ".install.json").write_text(json.dumps({"runtime": {"version": "0.2.0-dev.32.32"}}))
                make_runtime_zip(state_dir / "kiln" / "bundles" / "kiln-runtime-0.2.0-dev.32.33.zip", "0.2.0-dev.32.33", ["11111111"])
                fake_kctl = state_dir / "kiln" / "bin" / "kilnctl"
                fake_kctl.parent.mkdir(parents=True, exist_ok=True)
                fake_kctl.write_text("#!/bin/sh\nexit 0\n")
                fake_kctl.chmod(0o755)
                events: list[str] = []

                def failing_deploy(**_kw: object) -> None:
                    events.append("deploy")
                    raise RuntimeError("kilnctl deploy failed: the test says no")

                def start() -> None:
                    events.append("start")
                    if start_fails:
                        raise OSError("the start says no too")

                with mock.patch.object(updater, "resolve_target_kiln_release", return_value=("0.2.0-dev.32.33", "dev.32.33")), \
                     mock.patch.object(updater, "fetch_packs_index", return_value={"format": 1, "packs": []}), \
                     mock.patch.object(updater, "query_remote_steam_buildid", return_value="11111111"), \
                     mock.patch.object(updater, "deploy_kiln_bundle", side_effect=failing_deploy), \
                     mock.patch.object(updater, "sync_build_packs", side_effect=lambda *_: events.append("build_packs")), \
                     mock.patch.object(updater, "log_error", side_effect=lambda m: events.append(f"error:{m}")):
                    with self.assertRaisesRegex(RuntimeError, "the test says no"):
                        updater.apply_coordinated_update(
                            environ=env,
                            is_running_cb=lambda: running,
                            stop_server_cb=lambda: events.append("stop"),
                            start_server_cb=start,
                        )
                if running:
                    self.assertEqual(events[:2], ["stop", "deploy"])
                    self.assertEqual(events[3], "start")
                    self.assertIn("the test says no", events[2])
                    self.assertTrue(events[2].startswith("error:The update failed"))
                    if start_fails:
                        self.assertEqual(len(events), 5)
                        self.assertTrue(events[4].startswith("error:Starting the server after the failed update failed too"), events)
                        self.assertIn("the start says no too", events[4])
                    else:
                        self.assertEqual(len(events), 4)
                else:
                    self.assertEqual(events, ["deploy"])

    def test_apply_coordinated_update_supported_build_updates_cleanly(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            env = make_env_for_root(root)
            server_dir = root / "server"
            state_dir = root / "state"
            (server_dir / "enshrouded_server.exe").write_bytes(b"MZ-111")
            (server_dir / "savegame").mkdir(parents=True, exist_ok=True)
            (server_dir / "savegame" / "world.dat").write_bytes(b"save")
            (server_dir / "dinput8.dll").write_bytes(b"dll")
            (server_dir / "steamapps").mkdir(parents=True, exist_ok=True)
            (server_dir / "steamapps" / "appmanifest_2278520.acf").write_text('"buildid" "11111111"\n')
            (server_dir / "kiln").mkdir(parents=True, exist_ok=True)
            (server_dir / "kiln" / ".install.json").write_text(json.dumps({"runtime": {"version": "0.2.0-dev.32.33"}}))

            make_runtime_zip(
                state_dir / "kiln" / "bundles" / "kiln-runtime-0.2.0-dev.32.33.zip",
                "0.2.0-dev.32.33",
                ["11111111", "22222222"],
            )
            fake_kctl = state_dir / "kiln" / "bin" / "kilnctl"
            fake_kctl.parent.mkdir(parents=True, exist_ok=True)
            fake_kctl.write_text("#!/bin/sh\nexit 0\n")
            fake_kctl.chmod(0o755)

            events: list[str] = []

            def fake_steam_update(sdir: Path, *_a: object) -> None:
                events.append("steam_update")
                (sdir / "enshrouded_server.exe").write_bytes(b"MZ-222")
                (sdir / "steamapps" / "appmanifest_2278520.acf").write_text('"buildid" "22222222"\n')

            with mock.patch.object(updater, "resolve_target_kiln_release", return_value=("0.2.0-dev.32.33", "dev.32.33")), \
                 mock.patch.object(updater, "fetch_packs_index", return_value={"format": 1, "packs": []}), \
                 mock.patch.object(updater, "query_remote_steam_buildid", return_value="22222222"), \
                 mock.patch.object(updater, "run_steamcmd_app_update", side_effect=fake_steam_update), \
                 mock.patch.object(updater, "deploy_kiln_bundle", side_effect=lambda **_: events.append("deploy")), \
                 mock.patch.object(updater, "sync_build_packs", side_effect=lambda *_: events.append("build_packs")):
                plan = updater.apply_coordinated_update(
                    environ=env,
                    is_running_cb=lambda: False,
                    stop_server_cb=lambda: events.append("stop"),
                    start_server_cb=lambda: events.append("start"),
                )

            self.assertEqual(plan.game_update_action, "update")
            self.assertEqual(events, ["steam_update", "deploy", "build_packs"])
            state_doc = json.loads((state_dir / "update-state.json").read_text())
            self.assertEqual(state_doc["gameUpdateAction"], "update")

    def test_supported_builds_respects_verified_flag_and_serverpack_sigdb_fallback(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            rt_zip = root / "kiln-runtime-0.2.0-dev.33.zip"
            with zipfile.ZipFile(rt_zip, "w") as zf:
                zf.writestr(
                    "kiln-runtime.json",
                    json.dumps(
                        {
                            "format": 1,
                            "kiln": "0.2.0-dev.33",
                            "version": "0.2.0-dev.33+20261209.abc1234",
                            "builds": {
                                "server": [
                                    {"steamBuild": "26430253", "sha256": "1" * 64, "verified": True},
                                    {"steamBuild": "99999999", "sha256": "2" * 64, "verified": False},
                                ]
                            },
                        }
                    ),
                )
            self.assertEqual(updater.supported_builds_from_runtime_zip(rt_zip), {"26430253"})

            sp_zip = root / "kiln-server-0.2.0-dev.33.zip"
            with zipfile.ZipFile(sp_zip, "w") as zf:
                zf.writestr(
                    "kiln/sigdb/builds/server/a.json",
                    json.dumps({"sha256": "a" * 64, "steam_build": 26430253, "verified": True}),
                )
                zf.writestr(
                    "kiln/sigdb/builds/server/b.json",
                    json.dumps({"sha256": "b" * 64, "steam_build": 88888888, "verified": False}),
                )
            self.assertEqual(updater.supported_builds_from_runtime_zip(sp_zip), {"26430253"})

    def test_beta_to_beta_upgrade_creates_toml_and_detects_new_bundle_sha(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            env = make_env_for_root(root, KILN_CHANNEL="beta", KILN_VERSION="latest")
            server_dir = root / "server"
            state_dir = root / "state"
            (server_dir / "enshrouded_server.exe").write_bytes(b"MZ-111")
            (server_dir / "dinput8.dll").write_bytes(b"dll")
            (server_dir / "steamapps").mkdir(parents=True, exist_ok=True)
            (server_dir / "steamapps" / "appmanifest_2278520.acf").write_text('"buildid" "11111111"\n')

            bundle_b1 = make_runtime_zip(root / "b1.zip", "0.2.0-dev.33+20261208.1111111", ["11111111"])
            b1_sha = hashlib.sha256(bundle_b1.read_bytes()).hexdigest()
            (server_dir / "kiln").mkdir(parents=True, exist_ok=True)
            (server_dir / "kiln" / ".install.json").write_text(
                json.dumps({"runtime": {"version": "0.2.0-dev.33+20261208.1111111", "sha256": b1_sha}})
            )

            # Existing staged state from beta.1
            staged_bundle = state_dir / "kiln" / "bundles" / "kiln-runtime-0.2.0-dev.33.zip"
            staged_bundle.parent.mkdir(parents=True, exist_ok=True)
            staged_bundle.write_bytes(bundle_b1.read_bytes())
            fake_kctl = state_dir / "kiln" / "bin" / "kilnctl"
            fake_kctl.parent.mkdir(parents=True, exist_ok=True)
            fake_kctl.write_text("#!/bin/sh\nexit 0\n")
            fake_kctl.chmod(0o755)
            (state_dir / "kiln" / "staged-release.json").write_text(
                json.dumps({"format": 1, "folder": "0.2.0-dev.33-beta.1"})
            )

            bundle_b2 = make_runtime_zip(root / "b2.zip", "0.2.0-dev.33+20261209.2222222", ["11111111"])
            fetched_folders: list[str] = []

            def fake_fetch(folder: str, sdir: Path, **_kw: object) -> tuple[Path, Path]:
                fetched_folders.append(folder)
                staged_bundle.write_bytes(bundle_b2.read_bytes())
                return fake_kctl, staged_bundle

            toml_seen: list[bool] = []

            def fake_deploy(**_kw: object) -> None:
                toml_seen.append(config_sync.instance_toml_path(env).is_file())

            with mock.patch.object(updater, "resolve_target_kiln_release", return_value=("0.2.0-dev.33+beta.2", "0.2.0-dev.33-beta.2")), \
                 mock.patch.object(updater, "fetch_and_stage_kiln_release", side_effect=fake_fetch), \
                 mock.patch.object(updater, "fetch_packs_index", return_value={"format": 1, "packs": []}), \
                 mock.patch.object(updater, "query_remote_steam_buildid", return_value="11111111"), \
                 mock.patch.object(updater, "deploy_kiln_bundle", side_effect=fake_deploy), \
                 mock.patch.object(updater, "sync_build_packs"):
                plan = updater.apply_coordinated_update(environ=env)

            self.assertEqual(fetched_folders, ["0.2.0-dev.33-beta.2"])
            self.assertTrue(plan.kiln_needs_update)
            self.assertEqual(toml_seen, [True])

    # fetch-artifacts.sh runs only inside `docker build`, whose image installs jq (Dockerfile); a test host without jq
    # (win1's WSL) lacks a build tool, not a product part
    @unittest.skipUnless(shutil.which("jq"), "jq is not installed here; fetch-artifacts.sh needs it to read the feed (the image build installs it)")
    def test_fetch_artifacts_resolves_beta_folder_and_runtime_zip(self) -> None:
        script = Path(__file__).resolve().parent.parent / "scripts" / "fetch-artifacts.sh"
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            srv_root = root / "web"
            dl_dir = srv_root / "downloads" / "0.2.0-dev.33-beta.1" / "runtime"
            dl_dir.mkdir(parents=True)
            rt_zip = make_runtime_zip(dl_dir / "kiln-runtime-0.2.0-dev.33.zip", "0.2.0-dev.33", ["26430253"])
            kctl_bin = dl_dir / "kilnctl"
            kctl_bin.write_text("#!/bin/sh\necho kilnctl\n")
            rt_sha = hashlib.sha256(rt_zip.read_bytes()).hexdigest()
            kctl_sha = hashlib.sha256(kctl_bin.read_bytes()).hexdigest()
            (srv_root / "downloads" / "0.2.0-dev.33-beta.1" / "SHA256SUMS").write_text(
                f"{kctl_sha}  runtime/kilnctl\n{rt_sha}  runtime/kiln-runtime-0.2.0-dev.33.zip\n"
            )
            (srv_root / "feed.json").write_text(
                json.dumps({"format": 1, "latest": {"beta": {"version": "0.2.0-dev.33+beta.1"}}})
            )

            class _QuietHandler(http.server.SimpleHTTPRequestHandler):
                def __init__(self, *args: object, **kwargs: object) -> None:
                    super().__init__(*args, directory=str(srv_root), **kwargs)

                def log_message(self, format: str, *args: object) -> None:
                    _ = format, args

            server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), _QuietHandler)
            th = threading.Thread(target=server.serve_forever, daemon=True)
            th.start()
            try:
                port = server.server_address[1]
                out_kiln = root / "opt-kiln"
                dest_kctl = root / "bin" / "kilnctl"
                empty_artifacts = root / "empty-artifacts"
                empty_artifacts.mkdir()
                res = subprocess.run(
                    [str(script)],
                    env={
                        **os.environ,
                        "KILN_CHANNEL": "beta",
                        "KILN_VERSION": "latest",
                        "KILN_FEED_URL": f"http://127.0.0.1:{port}/feed.json",
                        "KILN_DOWNLOADS_BASE": f"http://127.0.0.1:{port}/downloads",
                        "ARTIFACTS_DIR": str(empty_artifacts),
                        "KILN_ROOT": str(out_kiln),
                        "KILNCTL_DEST": str(dest_kctl),
                    },
                    capture_output=True,
                    text=True,
                    check=False,
                )
            finally:
                server.shutdown()
                server.server_close()

            self.assertEqual(res.returncode, 0, msg=res.stderr)
            self.assertTrue(dest_kctl.is_file())
            self.assertTrue((out_kiln / "bundle" / "kiln-runtime-0.2.0-dev.33.zip").is_file())
            self.assertEqual((out_kiln / "version").read_text().strip(), "0.2.0-dev.33+beta.1")

    def test_apply_coordinated_update_does_not_redeploy_older_bundle_when_new_fetch_fails(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            env = make_env_for_root(root, KILN_CHANNEL="dev", KILN_VERSION="latest")
            server_dir = root / "server"
            state_dir = root / "state"
            baked_dir = root / "baked"
            baked_dir.mkdir(parents=True)
            (server_dir / "enshrouded_server.exe").write_bytes(b"MZ-111")
            (server_dir / "dinput8.dll").write_bytes(b"dll")
            (server_dir / "steamapps").mkdir(parents=True, exist_ok=True)
            (server_dir / "steamapps" / "appmanifest_2278520.acf").write_text('"buildid" "11111111"\n')

            old_bundle = make_runtime_zip(baked_dir / "kiln-runtime-0.2.0-dev.32.33.zip", "0.2.0-dev.32.33", ["11111111"])
            old_sha = hashlib.sha256(old_bundle.read_bytes()).hexdigest()
            (server_dir / "kiln").mkdir(parents=True, exist_ok=True)
            (server_dir / "kiln" / ".install.json").write_text(
                json.dumps({"runtime": {"version": "0.2.0-dev.32.33", "sha256": old_sha}})
            )

            events: list[str] = []
            with mock.patch.object(updater, "BAKED_BUNDLE_DIR", baked_dir), \
                 mock.patch.object(updater, "resolve_target_kiln_release", return_value=("0.2.0-dev.32.34", "0.2.0-dev.32.34")), \
                 mock.patch.object(updater, "fetch_and_stage_kiln_release", side_effect=RuntimeError("network timeout")), \
                 mock.patch.object(updater, "fetch_packs_index", return_value={"format": 1, "packs": []}), \
                 mock.patch.object(updater, "query_remote_steam_buildid", return_value="11111111"), \
                 mock.patch.object(updater, "deploy_kiln_bundle", side_effect=lambda **_: events.append("deploy")), \
                 mock.patch.object(updater, "sync_build_packs", side_effect=lambda *_: events.append("build_packs")):
                plan = updater.apply_coordinated_update(
                    environ=env,
                    is_running_cb=lambda: True,
                    stop_server_cb=lambda: events.append("stop"),
                    start_server_cb=lambda: events.append("start"),
                )

            self.assertTrue(plan.kiln_needs_update)
            self.assertNotIn("stop", events)
            self.assertNotIn("deploy", events)
            self.assertEqual(events, ["build_packs"])

    def test_fetch_artifacts_local_sha_with_plus_and_beta_version_recording(self) -> None:
        script = Path(__file__).resolve().parent.parent / "scripts" / "fetch-artifacts.sh"
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            art_dir = root / "artifacts"
            art_dir.mkdir()
            kctl = art_dir / "kilnctl"
            kctl.write_text("#!/bin/sh\necho kilnctl\n")
            rt = make_runtime_zip(art_dir / "kiln-runtime-0.2.0-dev.32+test.1.zip", "0.2.0-dev.32+test.1", ["11111111"])
            kctl_sha = hashlib.sha256(kctl.read_bytes()).hexdigest()
            rt_sha = hashlib.sha256(rt.read_bytes()).hexdigest()
            (art_dir / "SHA256SUMS").write_text(
                f"{kctl_sha}  runtime/kilnctl\n{rt_sha}  runtime/kiln-runtime-0.2.0-dev.32+test.1.zip\n"
            )
            out_kiln = root / "opt-kiln"
            dest_kctl = root / "bin" / "kilnctl"
            res = subprocess.run(
                [str(script)],
                env={
                    **os.environ,
                    "KILN_CHANNEL": "beta",
                    "KILN_VERSION": "0.2.0-dev.32.33-beta.1",
                    "ARTIFACTS_DIR": str(art_dir),
                    "KILN_ROOT": str(out_kiln),
                    "KILNCTL_DEST": str(dest_kctl),
                },
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertEqual(res.returncode, 0, msg=res.stderr)
            self.assertEqual((out_kiln / "version").read_text().strip(), "0.2.0-dev.32.33+beta.1")

    def test_steamcmd_0x6_clears_stale_appmanifest_and_retries_once(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            srv = root / "server"
            steamapps = srv / "steamapps"
            (steamapps / "downloading").mkdir(parents=True)
            (steamapps / "temp").mkdir(parents=True)
            acf = steamapps / "appmanifest_2278520.acf"
            acf.write_text('"AppState" { "buildid" "27054986" }\n')
            (srv / "savegame").mkdir(parents=True)
            save_file = srv / "savegame" / "world.bin"
            save_file.write_bytes(b"keep-me")
            calls = root / "calls.txt"
            fake_sc = root / "steamcmd.sh"
            fake_sc.write_text(
                "#!/bin/sh\n"
                f"echo run >> {json.dumps(str(calls))}\n"
                f"if [ -f {json.dumps(str(acf))} ]; then\n"
                "  echo \"Error! App '2278520' state is 0x6 after update job.\"\n"
                "  exit 8\n"
                "fi\n"
                f"printf 'MZ' > {json.dumps(str(srv / 'enshrouded_server.exe'))}\n"
                "echo \"Success! App '2278520' fully installed.\"\n"
                "exit 0\n"
            )
            fake_sc.chmod(0o755)
            updater.run_steamcmd_app_update(srv, steamcmd_bin=str(fake_sc))
            self.assertEqual(len(calls.read_text().splitlines()), 2)
            self.assertFalse(acf.exists())
            self.assertTrue(save_file.is_file())
            self.assertEqual(save_file.read_bytes(), b"keep-me")

    def test_steamcmd_missing_configuration_loads_app_info_and_retries_once(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            srv = root / "server"
            srv.mkdir()
            calls = root / "calls.txt"
            fake_sc = root / "steamcmd.sh"
            # fails app_update with "Missing configuration" unless app_info_update ran first in the same session
            fake_sc.write_text(
                "#!/bin/sh\n"
                f"echo \"$*\" >> {json.dumps(str(calls))}\n"
                "case \" $* \" in\n"
                "  *' +app_info_update 1 '*) ;;\n"
                "  *) echo \"ERROR! Failed to install app '2278520' (Missing configuration)\"; exit 8 ;;\n"
                "esac\n"
                f"printf 'MZ' > {json.dumps(str(srv / 'enshrouded_server.exe'))}\n"
                "echo \"Success! App '2278520' fully installed.\"\n"
                "exit 0\n"
            )
            fake_sc.chmod(0o755)
            updater.run_steamcmd_app_update(srv, steamcmd_bin=str(fake_sc))
            runs = calls.read_text().splitlines()
            self.assertEqual(len(runs), 2)
            self.assertNotIn("+app_info_update", runs[0])
            self.assertIn("+login anonymous +app_info_update 1 +app_update 2278520 validate +quit", runs[1])
            self.assertTrue((srv / "enshrouded_server.exe").is_file())

    def test_steamcmd_missing_configuration_retries_only_once(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            srv = root / "server"
            srv.mkdir()
            calls = root / "calls.txt"
            fake_sc = root / "steamcmd.sh"
            fake_sc.write_text(
                "#!/bin/sh\n"
                f"echo run >> {json.dumps(str(calls))}\n"
                "echo \"ERROR! Failed to install app '2278520' (Missing configuration)\"\n"
                "exit 8\n"
            )
            fake_sc.chmod(0o755)
            with self.assertRaisesRegex(RuntimeError, "Missing configuration"):
                updater.run_steamcmd_app_update(srv, steamcmd_bin=str(fake_sc))
            self.assertEqual(len(calls.read_text().splitlines()), 2)

    def test_container_kilnctl_command_prefers_staged_over_baked_and_falls_back(self) -> None:
        docker_dir = Path(__file__).resolve().parent.parent
        wrapper = docker_dir / "scripts" / "kilnctl"
        dockerfile_text = (docker_dir / "Dockerfile").read_text(encoding="utf-8")
        self.assertTrue(wrapper.is_file(), f"missing container kilnctl wrapper: {wrapper}")
        self.assertEqual(updater.BAKED_KILNCTL, Path("/opt/kiln/bin/kilnctl"))
        self.assertIn("COPY scripts/kilnctl /usr/local/bin/kilnctl", dockerfile_text)
        self.assertIn("KILNCTL_DEST=/opt/kiln/bin/kilnctl", dockerfile_text)

        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            state_dir = root / "state"
            baked = root / "opt-kiln" / "bin" / "kilnctl"
            baked.parent.mkdir(parents=True)
            baked.write_text("#!/bin/sh\nprintf 'baked:%s\\n' \"$*\"\n")
            baked.chmod(0o755)

            base_env = {
                "PATH": os.environ.get("PATH", "/usr/bin:/bin"),
                "DATA_DIR": str(root),
                "STATE_DIR": str(state_dir),
                "KILN_CLI_ENV": str(docker_dir / "scripts" / "_cli_env.sh"),
                "KILN_BAKED_KILNCTL": str(baked),
            }

            # Before any auto-update: falls back to baked /opt/kiln/bin/kilnctl
            res_baked = subprocess.run(
                ["bash", str(wrapper), "--version", "arg with spaces"],
                env=base_env,
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertEqual(res_baked.returncode, 0, res_baked.stderr)
            self.assertEqual(res_baked.stdout.strip(), "baked:--version arg with spaces")

            # After auto-update stages /data/state/kiln/bin/kilnctl: wrapper runs the staged binary
            staged = state_dir / "kiln" / "bin" / "kilnctl"
            staged.parent.mkdir(parents=True)
            staged.write_text("#!/bin/sh\nprintf 'staged:%s\\n' \"$*\"\n")
            staged.chmod(0o755)

            res_staged = subprocess.run(
                ["bash", str(wrapper), "--version"],
                env=base_env,
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertEqual(res_staged.returncode, 0, res_staged.stderr)
            self.assertEqual(res_staged.stdout.strip(), "staged:--version")

            with mock.patch.object(updater, "BAKED_KILNCTL", baked):
                self.assertEqual(updater.resolve_kilnctl_bin(state_dir), str(staged))
                staged.unlink()
                self.assertEqual(updater.resolve_kilnctl_bin(state_dir), str(baked))

            # fetch-artifacts.sh default KILNCTL_DEST places the baked binary under $KILN_ROOT/bin/kilnctl
            art_dir = root / "artifacts"
            art_dir.mkdir()
            (art_dir / "kilnctl").write_text("#!/bin/sh\necho baked\n")
            make_runtime_zip(art_dir / "kiln-runtime-0.2.0-dev.33.30.zip", "0.2.0-dev.33.30", ["11111111"])
            out_kiln = root / "fetched-opt-kiln"
            fetch_res = subprocess.run(
                [str(docker_dir / "scripts" / "fetch-artifacts.sh")],
                env={
                    **os.environ,
                    "KILN_CHANNEL": "dev",
                    "KILN_VERSION": "0.2.0-dev.33.30",
                    "ARTIFACTS_DIR": str(art_dir),
                    "KILN_ROOT": str(out_kiln),
                },
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertEqual(fetch_res.returncode, 0, fetch_res.stderr)
            self.assertTrue((out_kiln / "bin" / "kilnctl").is_file())
            self.assertTrue(os.access(out_kiln / "bin" / "kilnctl", os.X_OK))

    def test_container_kilnctl_wrapper_drops_root_before_running_staged(self) -> None:
        docker_dir = Path(__file__).resolve().parent.parent
        wrapper = docker_dir / "scripts" / "kilnctl"
        self.assertTrue(wrapper.is_file(), f"missing container kilnctl wrapper: {wrapper}")
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            fake_bin = root / "fake-bin"
            fake_bin.mkdir()
            calls_log = root / "calls.log"
            (fake_bin / "id").write_text("#!/bin/sh\necho 0\n")
            (fake_bin / "id").chmod(0o755)
            (fake_bin / "gosu").write_text(
                "#!/bin/sh\n"
                f"printf 'gosu:%s\\n' \"$1\" >> {json.dumps(str(calls_log))}\n"
                "shift\n"
                "exec \"$@\"\n"
            )
            (fake_bin / "gosu").chmod(0o755)

            state_dir = root / "state"
            staged = state_dir / "kiln" / "bin" / "kilnctl"
            staged.parent.mkdir(parents=True)
            staged.write_text("#!/bin/sh\nprintf 'ran-staged:%s|%s\\n' \"$XDG_CONFIG_HOME\" \"$*\"\n")
            staged.chmod(0o755)
            baked = root / "opt-kiln" / "bin" / "kilnctl"
            baked.parent.mkdir(parents=True)
            baked.write_text("#!/bin/sh\necho ran-baked\n")
            baked.chmod(0o755)

            res = subprocess.run(
                ["bash", str(wrapper), "status", "enshrouded"],
                env={
                    "PATH": f"{fake_bin}{os.pathsep}{os.environ.get('PATH', '/usr/bin:/bin')}",
                    "PUID": "1026",
                    "PGID": "100",
                    "DATA_DIR": str(root),
                    "STATE_DIR": str(state_dir),
                    "XDG_CONFIG_HOME": "/data/state/xdg/config",
                    "KILN_CLI_ENV": str(docker_dir / "scripts" / "_cli_env.sh"),
                    "KILN_BAKED_KILNCTL": str(baked),
                },
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertEqual(res.returncode, 0, res.stderr)
            self.assertEqual(calls_log.read_text().strip(), "gosu:1026:100")
            self.assertEqual(res.stdout.strip(), f"ran-staged:{state_dir}/xdg/config|status enshrouded")

    def test_outdated_image_logged_once_when_installed_or_target_kiln_is_newer(self) -> None:
        from kiln_docker import manager

        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            env = make_env_for_root(root, UPDATE_ON_START="false", BACKUP_ON_STOP="false")
            server_dir = root / "server"
            state_dir = root / "state"
            (server_dir / "enshrouded_server.exe").write_bytes(b"MZ-111")
            (server_dir / "dinput8.dll").write_bytes(b"dll")
            (server_dir / "steamapps").mkdir(parents=True, exist_ok=True)
            (server_dir / "steamapps" / "appmanifest_2278520.acf").write_text('"buildid" "11111111"\n')
            (server_dir / "kiln").mkdir(parents=True, exist_ok=True)
            (server_dir / "kiln" / ".install.json").write_text(
                json.dumps({"runtime": {"version": "0.2.0-dev.33.29+20261223.abcdef0"}})
            )
            make_runtime_zip(
                state_dir / "kiln" / "bundles" / "kiln-runtime-0.2.0-dev.33.29.zip",
                "0.2.0-dev.33.29",
                ["11111111"],
            )
            fake_kctl = state_dir / "kiln" / "bin" / "kilnctl"
            fake_kctl.parent.mkdir(parents=True, exist_ok=True)
            fake_kctl.write_text("#!/bin/sh\nexit 0\n")
            fake_kctl.chmod(0o755)

            baked_version_file = root / "opt-kiln-version"
            baked_version_file.write_text("0.2.0-dev.33.10\n")

            warnings: list[str] = []
            with mock.patch.object(updater, "BAKED_VERSION_FILE", baked_version_file), \
                 mock.patch.object(updater, "resolve_target_kiln_release", return_value=("0.2.0-dev.33.29", "0.2.0-dev.33.29")), \
                 mock.patch.object(updater, "fetch_packs_index", return_value={"format": 1, "packs": []}), \
                 mock.patch.object(updater, "query_remote_steam_buildid", return_value="11111111"), \
                 mock.patch.object(updater, "sync_build_packs"), \
                 mock.patch.object(updater, "log_warn", side_effect=warnings.append):
                if hasattr(updater, "reset_outdated_image_warning"):
                    updater.reset_outdated_image_warning()
                updater.apply_coordinated_update(environ=env)
                updater.apply_coordinated_update(environ=env)

            outdated_msgs = [w for w in warnings if "image" in w.lower() and "0.2.0-dev.33.10" in w]
            self.assertEqual(len(outdated_msgs), 1, f"expected exactly one outdated-image warning, got: {warnings}")
            self.assertIn("0.2.0-dev.33.29", outdated_msgs[0])

            # Same version or newer baked image (pinned older target) logs nothing
            warnings.clear()
            baked_version_file.write_text("0.2.0-dev.33.29\n")
            with mock.patch.object(updater, "BAKED_VERSION_FILE", baked_version_file), \
                 mock.patch.object(updater, "log_warn", side_effect=warnings.append):
                if hasattr(updater, "reset_outdated_image_warning"):
                    updater.reset_outdated_image_warning()
                updater.warn_if_image_outdated(installed_version="0.2.0-dev.33.29+20261223.abcdef0", target_version="0.2.0-dev.33.29")
                updater.warn_if_image_outdated(installed_version="0.2.0-dev.33.10", target_version="0.2.0-dev.33.10")
            self.assertEqual(warnings, [])

            # Beta channel: +beta.2 is newer than baked +beta.1, warned once
            warnings.clear()
            baked_version_file.write_text("0.2.0-dev.33+beta.1\n")
            with mock.patch.object(updater, "BAKED_VERSION_FILE", baked_version_file), \
                 mock.patch.object(updater, "log_warn", side_effect=warnings.append):
                if hasattr(updater, "reset_outdated_image_warning"):
                    updater.reset_outdated_image_warning()
                updater.warn_if_image_outdated(installed_version="0.2.0-dev.33+20261208.1111111", target_version="0.2.0-dev.33+beta.2")
                updater.warn_if_image_outdated(installed_version="0.2.0-dev.33+20261208.1111111", target_version="0.2.0-dev.33+beta.2")
            self.assertEqual(len(warnings), 1)
            self.assertIn("0.2.0-dev.33+beta.1", warnings[0])
            self.assertIn("0.2.0-dev.33+beta.2", warnings[0])

            # UPDATE_ON_START=false still warns once at manager startup when installed Kiln is newer than image
            warnings.clear()
            baked_version_file.write_text("0.2.0-dev.33.10\n")
            mgr = manager.ServerManager(environ=env, enable_socket=False)
            with mock.patch.object(updater, "BAKED_VERSION_FILE", baked_version_file), \
                 mock.patch.object(updater, "log_warn", side_effect=warnings.append):
                if hasattr(updater, "reset_outdated_image_warning"):
                    updater.reset_outdated_image_warning()
                mgr._bootstrap_update()
                mgr._bootstrap_update()
            self.assertEqual(len(warnings), 1)
            self.assertIn("0.2.0-dev.33.10", warnings[0])
            self.assertIn("0.2.0-dev.33.29", warnings[0])

    def test_upgraded_image_matching_target_uses_baked_kilnctl_and_clears_older_staged(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            env = make_env_for_root(root, BACKUP_BEFORE_UPDATE="false")
            server_dir = root / "server"
            state_dir = root / "state"
            baked_dir = root / "opt-kiln" / "bundle"
            baked_kctl = root / "opt-kiln" / "bin" / "kilnctl"
            baked_ver = root / "opt-kiln" / "version"
            baked_dir.mkdir(parents=True)
            baked_kctl.parent.mkdir(parents=True)
            baked_kctl.write_text("#!/bin/sh\nexit 0\n")
            baked_kctl.chmod(0o755)
            baked_ver.write_text("0.2.0-dev.33.30\n")
            make_runtime_zip(baked_dir / "kiln-runtime-0.2.0-dev.33.30.zip", "0.2.0-dev.33.30", ["11111111"])

            (server_dir / "enshrouded_server.exe").write_bytes(b"MZ-111")
            (server_dir / "dinput8.dll").write_bytes(b"dll")
            (server_dir / "steamapps").mkdir(parents=True, exist_ok=True)
            (server_dir / "steamapps" / "appmanifest_2278520.acf").write_text('"buildid" "11111111"\n')
            (server_dir / "kiln").mkdir(parents=True, exist_ok=True)
            (server_dir / "kiln" / ".install.json").write_text(json.dumps({"runtime": {"version": "0.2.0-dev.33.18"}}))

            # Leftover staged kilnctl from an earlier auto-update on an older image
            old_staged = state_dir / "kiln" / "bin" / "kilnctl"
            old_staged.parent.mkdir(parents=True, exist_ok=True)
            old_staged.write_text("#!/bin/sh\necho old-33.18\n")
            old_staged.chmod(0o755)
            staged_meta = state_dir / "kiln" / "staged-release.json"
            staged_meta.write_text(json.dumps({"format": 1, "folder": "0.2.0-dev.33.18"}))

            deploy_kctl: list[str] = []
            with mock.patch.object(updater, "BAKED_BUNDLE_DIR", baked_dir), \
                 mock.patch.object(updater, "BAKED_KILNCTL", baked_kctl), \
                 mock.patch.object(updater, "BAKED_VERSION_FILE", baked_ver), \
                 mock.patch.object(updater, "resolve_target_kiln_release", return_value=("0.2.0-dev.33.30", "0.2.0-dev.33.30")), \
                 mock.patch.object(updater, "fetch_and_stage_kiln_release", side_effect=AssertionError("should use baked image")), \
                 mock.patch.object(updater, "fetch_packs_index", return_value={"format": 1, "packs": []}), \
                 mock.patch.object(updater, "query_remote_steam_buildid", return_value="11111111"), \
                 mock.patch.object(updater, "deploy_kiln_bundle", side_effect=lambda **kw: deploy_kctl.append(str(kw["kilnctl_bin"]))), \
                 mock.patch.object(updater, "sync_build_packs"):
                updater.apply_coordinated_update(environ=env)

            self.assertEqual(deploy_kctl, [str(baked_kctl)])
            self.assertFalse(old_staged.exists())
            self.assertFalse(staged_meta.exists())
            with mock.patch.object(updater, "BAKED_KILNCTL", baked_kctl):
                self.assertEqual(updater.resolve_kilnctl_bin(state_dir), str(baked_kctl))

            # A hand-placed kilnctl without staged-release.json (e.g. control-live stub) is left alone
            old_staged.write_text("#!/bin/sh\necho custom-stub\n")
            old_staged.chmod(0o755)
            deploy_kctl.clear()
            with mock.patch.object(updater, "BAKED_BUNDLE_DIR", baked_dir), \
                 mock.patch.object(updater, "BAKED_KILNCTL", baked_kctl), \
                 mock.patch.object(updater, "BAKED_VERSION_FILE", baked_ver), \
                 mock.patch.object(updater, "resolve_target_kiln_release", return_value=("0.2.0-dev.33.30", "0.2.0-dev.33.30")), \
                 mock.patch.object(updater, "fetch_and_stage_kiln_release", side_effect=AssertionError("should use baked image")), \
                 mock.patch.object(updater, "fetch_packs_index", return_value={"format": 1, "packs": []}), \
                 mock.patch.object(updater, "query_remote_steam_buildid", return_value="11111111"), \
                 mock.patch.object(updater, "deploy_kiln_bundle", side_effect=lambda **kw: deploy_kctl.append(str(kw["kilnctl_bin"]))), \
                 mock.patch.object(updater, "sync_build_packs"):
                updater.apply_coordinated_update(environ=env)
            self.assertTrue(old_staged.exists())
            self.assertEqual(deploy_kctl, [str(old_staged)])

    def test_container_kilnctl_refuses_root_ids_missing_env_and_empty_staged(self) -> None:
        docker_dir = Path(__file__).resolve().parent.parent
        wrapper = docker_dir / "scripts" / "kilnctl"
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            fake_bin = root / "fake-bin"
            fake_bin.mkdir()
            calls_log = root / "calls.log"
            (fake_bin / "id").write_text("#!/bin/sh\necho 0\n")
            (fake_bin / "id").chmod(0o755)
            (fake_bin / "gosu").write_text(
                "#!/bin/sh\n"
                f"printf 'gosu:%s\\n' \"$1\" >> {json.dumps(str(calls_log))}\n"
                "shift\n"
                "exec \"$@\"\n"
            )
            (fake_bin / "gosu").chmod(0o755)

            state_dir = root / "state"
            staged = state_dir / "kiln" / "bin" / "kilnctl"
            staged.parent.mkdir(parents=True)
            staged.write_text("#!/bin/sh\necho ran-staged\n")
            staged.chmod(0o755)
            baked = root / "opt-kiln" / "bin" / "kilnctl"
            baked.parent.mkdir(parents=True)
            baked.write_text("#!/bin/sh\necho ran-baked\n")
            baked.chmod(0o755)

            base_root_env = {
                "PATH": f"{fake_bin}{os.pathsep}{os.environ.get('PATH', '/usr/bin:/bin')}",
                "DATA_DIR": str(root),
                "STATE_DIR": str(state_dir),
                "KILN_CLI_ENV": str(docker_dir / "scripts" / "_cli_env.sh"),
                "KILN_BAKED_KILNCTL": str(baked),
            }

            # Root or invalid PUID/PGID must be refused before gosu or staged kilnctl runs.
            for puid, pgid in (("0", "1000"), ("1000", "0"), ("root", "1000"), ("1000", "root"), ("4294967296", "1000"), ("abc", "1000")):
                calls_log.write_text("")
                res = subprocess.run(
                    ["bash", str(wrapper), "--version"],
                    env={**base_root_env, "PUID": puid, "PGID": pgid},
                    capture_output=True,
                    text=True,
                    check=False,
                )
                self.assertNotEqual(res.returncode, 0, f"PUID={puid} PGID={pgid} must fail: {res.stdout} {res.stderr}")
                self.assertEqual(calls_log.read_text().strip(), "", f"gosu must not run for {puid}:{pgid}")
                self.assertNotIn("ran-staged", res.stdout)

            # Missing _cli_env.sh as root must never fall through and execute staged kilnctl as root.
            res_no_env = subprocess.run(
                ["bash", str(wrapper), "--version"],
                env={**base_root_env, "PUID": "1000", "PGID": "1000", "KILN_CLI_ENV": str(root / "missing.sh")},
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertNotEqual(res_no_env.returncode, 0, f"missing cli_env as root must fail: {res_no_env.stdout}")
            self.assertNotIn("ran-staged", res_no_env.stdout)

            # A 0-byte executable file at the staged path must be skipped (not run as an empty script exiting 0).
            staged.write_bytes(b"")
            staged.chmod(0o755)
            nonroot_env = {
                "PATH": os.environ.get("PATH", "/usr/bin:/bin"),
                "DATA_DIR": str(root),
                "STATE_DIR": str(state_dir),
                "KILN_CLI_ENV": str(docker_dir / "scripts" / "_cli_env.sh"),
                "KILN_BAKED_KILNCTL": str(baked),
            }
            res_empty = subprocess.run(
                ["bash", str(wrapper), "--version"],
                env=nonroot_env,
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertEqual(res_empty.returncode, 0, res_empty.stderr)
            self.assertEqual(res_empty.stdout.strip(), "ran-baked")
            with mock.patch.object(updater, "BAKED_KILNCTL", baked):
                self.assertEqual(updater.resolve_kilnctl_bin(state_dir), str(baked))

            # Quoting and exit codes: empty args, flags, spaces, dollar signs, and non-zero exit codes pass intact.
            staged.write_text(
                "#!/usr/bin/env python3\n"
                "import json, sys\n"
                "print(json.dumps(sys.argv[1:]))\n"
                "sys.exit(42)\n"
            )
            staged.chmod(0o755)
            tricky = ["", "-n", "--", "a b", "$HOME", "'single'"]
            res_args = subprocess.run(
                ["bash", str(wrapper), *tricky],
                env={**base_root_env, "PUID": "1000", "PGID": "1000"},
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertEqual(res_args.returncode, 42, res_args.stderr)
            self.assertEqual(json.loads(res_args.stdout.strip()), tricky)

    def test_upgraded_image_retires_stale_staged_on_startup_and_handles_existing_bundle_and_rollback(self) -> None:
        from kiln_docker import manager

        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            state_dir = root / "state"
            server_dir = root / "server"
            baked_dir = root / "opt-kiln" / "bundle"
            baked_kctl = root / "opt-kiln" / "bin" / "kilnctl"
            baked_ver = root / "opt-kiln" / "version"
            baked_dir.mkdir(parents=True)
            baked_kctl.parent.mkdir(parents=True)
            baked_kctl.write_text("#!/bin/sh\nexit 0\n")
            baked_kctl.chmod(0o755)
            baked_ver.write_text("0.2.0-dev.33.30\n")
            make_runtime_zip(baked_dir / "kiln-runtime-0.2.0-dev.33.30.zip", "0.2.0-dev.33.30", ["11111111"])

            staged = state_dir / "kiln" / "bin" / "kilnctl"
            staged.parent.mkdir(parents=True, exist_ok=True)
            staged_meta = state_dir / "kiln" / "staged-release.json"

            # 1. UPDATE_ON_START=false over an old volume (staged 33.18 < baked 33.30): _bootstrap_config retires stale staged.
            staged.write_text("#!/bin/sh\necho old-33.18\n")
            staged.chmod(0o755)
            staged_meta.write_text(json.dumps({"format": 1, "folder": "0.2.0-dev.33.18"}))
            env_no_upd = make_env_for_root(root, UPDATE_ON_START="false")
            mgr = manager.ServerManager(environ=env_no_upd, enable_socket=False)
            with mock.patch.object(updater, "BAKED_KILNCTL", baked_kctl), \
                 mock.patch.object(updater, "BAKED_VERSION_FILE", baked_ver):
                mgr._bootstrap_config()
                self.assertFalse(staged.exists())
                self.assertFalse(staged_meta.exists())
                self.assertEqual(updater.resolve_kilnctl_bin(state_dir), str(baked_kctl))

            # 2. Pinned KILN_VERSION=0.2.0-dev.33.18 keeps staged 33.18 even on a 33.30 image.
            staged.write_text("#!/bin/sh\necho pinned-33.18\n")
            staged.chmod(0o755)
            staged_meta.write_text(json.dumps({"format": 1, "folder": "0.2.0-dev.33.18"}))
            env_pin = make_env_for_root(root, UPDATE_ON_START="false", KILN_VERSION="0.2.0-dev.33.18")
            with mock.patch.object(updater, "BAKED_KILNCTL", baked_kctl), \
                 mock.patch.object(updater, "BAKED_VERSION_FILE", baked_ver):
                manager.ServerManager(environ=env_pin, enable_socket=False)._bootstrap_config()
                self.assertTrue(staged.exists())
                self.assertEqual(updater.resolve_kilnctl_bin(state_dir), str(staged))

            # 3. Rollback to an older image (33.18) over a volume with newer staged 33.30 keeps staged 33.30.
            baked_ver.write_text("0.2.0-dev.33.18\n")
            staged.write_text("#!/bin/sh\necho newer-33.30\n")
            staged.chmod(0o755)
            staged_meta.write_text(json.dumps({"format": 1, "folder": "0.2.0-dev.33.30"}))
            with mock.patch.object(updater, "BAKED_KILNCTL", baked_kctl), \
                 mock.patch.object(updater, "BAKED_VERSION_FILE", baked_ver):
                manager.ServerManager(environ=env_no_upd, enable_socket=False)._bootstrap_config()
                self.assertTrue(staged.exists())
                self.assertEqual(updater.resolve_kilnctl_bin(state_dir), str(staged))

            # 4. Upgraded image (33.30) when state_dir/kiln/bundles/ ALREADY holds kiln-runtime-0.2.0-dev.33.30.zip:
            # must still match the baked image and retire staged without re-fetching.
            baked_ver.write_text("0.2.0-dev.33.30\n")
            (server_dir / "enshrouded_server.exe").write_bytes(b"MZ-111")
            (server_dir / "dinput8.dll").write_bytes(b"dll")
            (server_dir / "steamapps").mkdir(parents=True, exist_ok=True)
            (server_dir / "steamapps" / "appmanifest_2278520.acf").write_text('"buildid" "11111111"\n')
            (server_dir / "kiln").mkdir(parents=True, exist_ok=True)
            (server_dir / "kiln" / ".install.json").write_text(json.dumps({"runtime": {"version": "0.2.0-dev.33.30"}}))
            make_runtime_zip(state_dir / "kiln" / "bundles" / "kiln-runtime-0.2.0-dev.33.30.zip", "0.2.0-dev.33.30", ["11111111"])
            staged.write_text("#!/bin/sh\necho dup-33.30\n")
            staged.chmod(0o755)
            staged_meta.write_text(json.dumps({"format": 1, "folder": "0.2.0-dev.33.30"}))
            env_upd = make_env_for_root(root, BACKUP_BEFORE_UPDATE="false")
            with mock.patch.object(updater, "BAKED_BUNDLE_DIR", baked_dir), \
                 mock.patch.object(updater, "BAKED_KILNCTL", baked_kctl), \
                 mock.patch.object(updater, "BAKED_VERSION_FILE", baked_ver), \
                 mock.patch.object(updater, "resolve_target_kiln_release", return_value=("0.2.0-dev.33.30", "0.2.0-dev.33.30")), \
                 mock.patch.object(updater, "fetch_and_stage_kiln_release", side_effect=AssertionError("must not re-fetch")), \
                 mock.patch.object(updater, "fetch_packs_index", return_value={"format": 1, "packs": []}), \
                 mock.patch.object(updater, "query_remote_steam_buildid", return_value="11111111"), \
                 mock.patch.object(updater, "sync_build_packs"):
                updater.apply_coordinated_update(environ=env_upd)
            self.assertFalse(staged.exists())
            self.assertFalse(staged_meta.exists())

            # 5. Non-semver local baked version does not emit bogus outdated-image warnings.
            warnings: list[str] = []
            baked_ver.write_text("0.2-local\n")
            with mock.patch.object(updater, "BAKED_VERSION_FILE", baked_ver), \
                 mock.patch.object(updater, "log_warn", side_effect=warnings.append):
                updater.reset_outdated_image_warning()
                updater.warn_if_image_outdated(installed_version="0.2.0-dev.33.30", target_version="0.2.0-dev.33.30")
            self.assertEqual(warnings, [])


if __name__ == "__main__":
    unittest.main()
