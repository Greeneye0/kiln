# SPDX-License-Identifier: MIT
"""Offline tests for steam_watch.py: the app_info parser (recorded and hand-made steamcmd output), change detection, the
anonymous server fetch and its read-only copy, the alerts (inbox file + KilnBot payload without pings), retries and
bounds, dry runs, the lock, the private-HOME guard and the systemd unit files. Nothing here runs steamcmd, downloads or
posts: the Steam query, the fetch, the free-space probe and the Discord poster are fakes.

    python3 -m unittest discover -s tools/steam-watch
"""
from __future__ import annotations

import contextlib
import io
import json
import os
import stat
import sys
import tempfile
import unittest
from datetime import datetime, timedelta, timezone
from pathlib import Path
from unittest.mock import patch

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
import steam_watch as sw  # noqa: E402

FIX = HERE / "fixtures"
HANDMADE = (FIX / "handmade-app_info_print.txt").read_text()
GIB = 1 << 30


def setUpModule():
    # Even rejection tests must not probe the real owner's Steam directories.
    global _homes
    _homes = contextlib.ExitStack()
    home = Path(_homes.enter_context(tempfile.TemporaryDirectory()))
    _homes.enter_context(patch.object(sw, "_owner_home", return_value=home))
    _homes.enter_context(patch.object(Path, "home", return_value=home))


def tearDownModule():
    _homes.close()


def with_builds(text: str, server: str | None = None, client: str | None = None) -> str:
    if server:
        text = text.replace('"buildid"\t\t"27094742"', f'"buildid"\t\t"{server}"')
    if client:
        text = text.replace('"buildid"\t\t"27093864"', f'"buildid"\t\t"{client}"')
    return text


class Clock:
    def __init__(self):
        self.t = datetime(2026, 12, 3, 15, 0, 0, tzinfo=timezone.utc)

    def __call__(self):
        self.t += timedelta(seconds=150)
        return self.t


class FakeFetch:
    """Stands in for steamcmd's anonymous app_update: writes an exe, a DLL and the appmanifest into the target."""

    def __init__(self, build: str = "", fail: int = 0, exe: bytes = b"MZ fake server exe"):
        self.build, self.fail, self.exe, self.calls = build, fail, exe, []

    def __call__(self, target: Path, log: Path):
        self.calls.append(target)
        log.write_text("steamcmd log\n")
        if self.fail:
            self.fail -= 1
            raise sw.FetchError("ERROR! Failed to install app '2278520' (No connection)")
        target.mkdir(parents=True, exist_ok=True)
        (target / "enshrouded_server.exe").write_bytes(self.exe)
        (target / "steam_api64.dll").write_bytes(b"MZ dll")
        (target / "steamapps").mkdir(exist_ok=True)
        (target / "steamapps" / "appmanifest_2278520.acf").write_text(
            f'"AppState"\n{{\n\t"appid"\t\t"2278520"\n\t"buildid"\t\t"{self.build}"\n\t"StateFlags" "4"\n}}\n')


class FakePoster:
    def __init__(self, results=None):
        self.results = list(results or [])
        self.sent = []

    def __call__(self, payload: dict):
        r = self.results.pop(0) if self.results else (True, False, "200")
        if r[0]:
            self.sent.append(payload)
        return r


class Env:
    """A fixture tree laid out like /mnt/Dongus/kiln-wave (sfi/out/{steamhome,steam,binaries,steam-watch}, inbox)."""

    def __init__(self, tmp: Path, known=("server-27094742", "client-27093864")):
        self.root = tmp
        self.cfg = sw.Config.for_root(tmp)
        self.cfg.steam_home.mkdir(parents=True)
        for k in known:
            d = self.cfg.binaries / k
            d.mkdir(parents=True)
            (d / ("enshrouded_server.exe" if k.startswith("server") else "enshrouded.exe")).write_bytes(b"MZ old")
        self.text = HANDMADE
        self.query_calls = 0
        self.fetch = FakeFetch()
        self.poster = FakePoster()
        self.free = 100 * GIB
        self.clock = Clock()

    def query(self):
        self.query_calls += 1
        if isinstance(self.text, Exception):
            raise self.text
        return self.text

    def run(self, **kw):
        w = sw.Watcher(self.cfg, query=self.query, fetcher=self.fetch, poster=self.poster,
                       disk_free=lambda p: self.free, now=self.clock)
        with contextlib.redirect_stdout(io.StringIO()):
            return w.run(**kw)

    def inbox(self) -> list[list[str]]:
        p = self.cfg.inbox
        return [l.split("\t") for l in p.read_text().splitlines()] if p.exists() else []

    def state(self) -> dict:
        return json.loads(self.cfg.state_file.read_text())


class TestParse(unittest.TestCase):
    def test_handmade_both_apps(self):
        got = sw.read_builds(HANDMADE, "public")
        self.assertEqual(got["server"].buildid, "27094742")
        self.assertEqual(got["server"].timeupdated, 1796292290)
        self.assertEqual(got["client"].buildid, "27093864")
        self.assertIsNone(got["server"].error)
        self.assertEqual(got["server"].install_bytes, 8104153167)

    def test_recorded_fixtures(self):
        recorded = sorted(FIX.glob("recorded-*.txt"))
        self.assertTrue(recorded, "no recorded steamcmd app_info_print fixture")
        for f in recorded:
            got = sw.read_builds(f.read_text(errors="replace"), "public")
            for side in ("server", "client"):
                self.assertIsNone(got[side].error, f"{f.name} {side}: {got[side].error}")
                self.assertTrue(got[side].buildid.isdigit(), f"{f.name} {side}")
                self.assertGreater(got[side].timeupdated or 0, 1_700_000_000)
            self.assertGreater(got["server"].install_bytes or 0, 4 * GIB, f.name)

    def test_other_branch_and_escapes(self):
        apps = sw.parse_app_info(HANDMADE)
        exp = apps["1203620"]["depots"]["branches"]["experimental"]
        self.assertEqual(exp["description"], 'Testing "next" patch')
        self.assertEqual(sw.read_builds(HANDMADE, "experimental")["client"].buildid, "27100001")
        self.assertIsNotNone(sw.read_builds(HANDMADE, "experimental")["server"].error)

    def test_missing_app_fails_closed(self):
        text = HANDMADE.split('[0mAppID : 1203620')[0] + "No app info for AppID 1203620 found, requesting...\n"
        got = sw.read_builds(text, "public")
        self.assertEqual(got["server"].buildid, "27094742")
        self.assertIsNone(got["client"].buildid)
        self.assertIn("1203620", got["client"].error)

    def test_malformed_never_raises(self):
        for text in ("", '"2278520"\n{\n\t"depots"\n\t{\n', '"2278520"\n{\n"depots" { "branches" { "public" { "buildid" "x27" } } }\n}\n',
                     '"2278520"\n{\n"depots" { "branches" { "public" { "timeupdated" "1" } } }\n}\n'):
            got = sw.read_builds(text, "public")
            self.assertIsNone(got["server"].buildid, repr(text))
            self.assertTrue(got["server"].error)

    def test_ansi_noise(self):
        noisy = HANDMADE.replace('"buildid"', '\x1b[0m"buildid"', 1)
        self.assertEqual(sw.read_builds(noisy, "public")["server"].buildid, "27094742")

    def test_manifest_buildid(self):
        acf = '"AppState"\n{\n\t"appid"\t\t"2278520"\n\t"buildid"\t\t"27094742"\n\t"StateFlags"\t\t"4"\n}\n'
        self.assertEqual(sw.manifest_buildid(acf), "27094742")
        self.assertIsNone(sw.manifest_buildid("garbage"))

    def test_local_time_12h(self):
        self.assertEqual(sw.local_time(1796292290), "5:04 AM EST")


class TestCommands(unittest.TestCase):
    def test_query_and_fetch_args(self):
        cfg = sw.Config.for_root(Path("/x"))
        q = sw.query_args(cfg)
        self.assertEqual(q[q.index("+login") + 1], "anonymous")
        self.assertIn("+app_info_update", q)
        self.assertIn("2278520", q)
        self.assertIn("1203620", q)
        self.assertNotIn("+app_update", q)
        self.assertEqual(q[-1], "+quit")
        f = sw.fetch_args(cfg, Path("/x/sfi/out/steam/server-1.partial"))
        self.assertLess(f.index("+force_install_dir"), f.index("+login"))
        self.assertEqual(f[f.index("+login") + 1], "anonymous")
        self.assertEqual(f[f.index("+app_update") + 1], "2278520")
        self.assertNotIn("1203620", f)  # the client is never downloaded

    def test_private_env(self):
        cfg = sw.Config.for_root(Path("/x"))
        old = dict(os.environ)
        os.environ["XDG_DATA_HOME"] = str(Path.home() / ".local/share")
        os.environ["DISPLAY"] = ":0"
        try:
            env = sw.steam_env(cfg)
        finally:
            os.environ.clear()
            os.environ.update(old)
        self.assertEqual(env["HOME"], str(cfg.steam_home))
        for k in ("XDG_DATA_HOME", "XDG_CONFIG_HOME", "XDG_CACHE_HOME"):
            self.assertTrue(env[k].startswith(str(cfg.steam_home)), k)
        self.assertNotIn("DISPLAY", env)

    def test_refuses_owner_steam(self):
        home = Path.home()
        for bad in (home / ".local/share/Steam", home / ".local/share/Steam/x", home, home / ".steam", home / ".steam/steam"):
            cfg = sw.Config.for_root(Path("/x"))
            cfg.steam_home = bad
            with self.assertRaises(sw.ConfigError, msg=str(bad)):
                cfg.check()
        sw.Config.for_root(Path("/x")).check()

    def test_payload_no_pings(self):
        p = sw.discord_payload("hi @everyone and <@123> " + "x" * 3000)
        self.assertEqual(p["allowed_mentions"], {"parse": []})
        self.assertNotIn("@everyone", p["content"])
        self.assertNotIn("<@123>", p["content"])
        self.assertLessEqual(len(p["content"]), 2000)

    def test_token_file(self):
        with tempfile.TemporaryDirectory() as t:
            f = Path(t) / "kilnbot.env"
            f.write_text('# x\nKILNBOT_GUILD_ID=1\nexport KILNBOT_TOKEN="abc.def"\n')
            self.assertEqual(sw.read_token(f), "abc.def")
            self.assertIsNone(sw.read_token(Path(t) / "missing.env"))

    def test_poster_errors_never_carry_token(self):
        import urllib.error

        def boom(req, timeout):
            self.assertEqual(req.get_header("Authorization"), "Bot SECRET-TOKEN")
            raise urllib.error.HTTPError(req.full_url, 429, "Too Many Requests SECRET-TOKEN", {}, io.BytesIO(b"{}"))

        ok, retry, detail = sw.post_discord("SECRET-TOKEN", "1572484408068542494", {"content": "x"}, urlopen=boom)
        self.assertFalse(ok)
        self.assertTrue(retry)
        self.assertNotIn("SECRET", detail)

        def good(req, timeout):
            self.assertIn("/channels/1572484408068542494/messages", req.full_url)
            body = json.loads(req.data)
            self.assertEqual(body["allowed_mentions"], {"parse": []})
            return contextlib.nullcontext(io.BytesIO(b"{}"))

        self.assertEqual(sw.post_discord("T", "1572484408068542494", sw.discord_payload("x"), urlopen=good)[0], True)


FAKE_STEAMCMD = """#!/usr/bin/env python3
import json, os, sys, time
args = sys.argv[1:]
home = os.environ["HOME"]
with open(os.path.join(home, "calls.jsonl"), "a") as f:
    f.write(json.dumps({"args": args, "env": dict(os.environ)}) + "\\n")
mode = open(os.path.join(home, "mode")).read().strip()
if mode == "hang":
    time.sleep(60)
if "+app_info_print" in args:
    sys.stdout.write(open(os.path.join(home, "appinfo.txt")).read())
    sys.exit(0)
d = args[args.index("+force_install_dir") + 1]
n = len(open(os.path.join(home, "calls.jsonl")).read().splitlines())
if mode == "missing-config-once" and n == 1:
    print("ERROR! Failed to install app '2278520' (Missing configuration)")
    sys.exit(8)
if mode == "fail":
    print("\\x1b[0mERROR! Failed to install app '2278520' (No subscription)")
    sys.exit(0)
os.makedirs(os.path.join(d, "steamapps"), exist_ok=True)
open(os.path.join(d, "enshrouded_server.exe"), "wb").write(b"MZ")
open(os.path.join(d, "steamapps", "appmanifest_2278520.acf"), "w").write('"AppState"\\n{\\n\\t"buildid"\\t\\t"27111111"\\n\\t"StateFlags" "4"\\n}\\n')
print(" Update state (0x61) downloading, progress: 45.23 (1 / 2)")
print("\\x1b[0mSuccess! App '2278520' fully installed.")
sys.exit(1 if mode == "success-but-bad-exit" else 0)
"""


class TestSteamcmdProcess(unittest.TestCase):
    """steam_query/steam_fetch against a fake steamcmd: the clean env, the arguments, the retry and the timeout."""

    def setUp(self):
        self._t = tempfile.TemporaryDirectory()
        root = Path(self._t.name)
        self.cfg = sw.Config.for_root(root)
        self.cfg.steam_home.mkdir(parents=True)
        fake = root / "fake-steamcmd"
        fake.write_text(FAKE_STEAMCMD)
        fake.chmod(0o755)
        self.cfg.steamcmd = str(fake)
        (self.cfg.steam_home / "appinfo.txt").write_text(HANDMADE)
        cache = self.cfg.steam_home / ".steam/appcache"
        cache.mkdir(parents=True)
        (cache / "appinfo.vdf").write_bytes(b"stale")

    def tearDown(self):
        self._t.cleanup()

    def mode(self, m):
        (self.cfg.steam_home / "mode").write_text(m)

    def calls(self):
        return [json.loads(l) for l in (self.cfg.steam_home / "calls.jsonl").read_text().splitlines()]

    def test_query(self):
        self.mode("ok")
        raw = Path(self._t.name) / "raw.txt"
        text = sw.steam_query(self.cfg, save_raw=raw)
        self.assertEqual(sw.read_builds(text)["server"].buildid, "27094742")
        self.assertEqual(raw.read_text(), text)
        self.assertFalse((self.cfg.steam_home / ".steam/appcache/appinfo.vdf").exists())
        c = self.calls()[0]
        self.assertEqual(c["args"], sw.query_args(self.cfg))
        self.assertEqual(c["env"]["HOME"], str(self.cfg.steam_home))
        self.assertTrue(c["env"]["XDG_DATA_HOME"].startswith(str(self.cfg.steam_home)))

    def test_query_timeout_kills(self):
        self.mode("hang")
        self.cfg.poll_timeout = 1
        t0 = __import__("time").monotonic()
        with self.assertRaises(sw.QueryError) as cm:
            sw.steam_query(self.cfg)
        self.assertIn("timed out", str(cm.exception))
        self.assertLess(__import__("time").monotonic() - t0, 20)

    def test_query_missing_program(self):
        self.cfg.steamcmd = str(Path(self._t.name) / "nope")
        with self.assertRaises(sw.QueryError):
            sw.steam_query(self.cfg)

    def test_fetch_second_run_after_missing_configuration(self):
        self.mode("missing-config-once")
        target = Path(self._t.name) / "steam/server-27111111.partial"
        log = Path(self._t.name) / "fetch.log"
        sw.steam_fetch(self.cfg, target, log)
        self.assertEqual(len(self.calls()), 2)
        self.assertTrue((target / "enshrouded_server.exe").is_file())
        self.assertIn("Missing configuration", log.read_text())
        self.assertEqual(self.calls()[0]["args"], sw.fetch_args(self.cfg, target))

    def test_fetch_failure_reports_steam_error(self):
        self.mode("fail")
        with self.assertRaises(sw.FetchError) as cm:
            sw.steam_fetch(self.cfg, Path(self._t.name) / "t.partial", Path(self._t.name) / "f.log")
        self.assertIn("No subscription", str(cm.exception))
        self.assertEqual(len(self.calls()), 2)

    def test_success_text_with_nonzero_exit_is_not_complete(self):
        self.mode("success-but-bad-exit")
        with self.assertRaises(sw.FetchError):
            sw.steam_fetch(self.cfg, Path(self._t.name) / "t.partial", Path(self._t.name) / "f.log")

    def test_watcher_end_to_end_with_fake_steamcmd(self):
        self.mode("ok")
        binaries = self.cfg.binaries
        for k, exe in (("server-27094742", "enshrouded_server.exe"), ("client-27093864", "enshrouded.exe")):
            (binaries / k).mkdir(parents=True)
            (binaries / k / exe).write_bytes(b"MZ")
        self.cfg.discord = "dry"
        with contextlib.redirect_stdout(io.StringIO()):
            sw.Watcher(self.cfg, disk_free=lambda p: 100 * GIB).run()
            (self.cfg.steam_home / "appinfo.txt").write_text(with_builds(HANDMADE, server="27111111"))
            sw.Watcher(self.cfg, disk_free=lambda p: 100 * GIB).run()
        self.assertTrue((binaries / "server-27111111" / "enshrouded_server.exe").is_file())
        self.assertTrue((self.cfg.steam_dir / "server-27111111" / "steamapps").is_dir())
        kinds = [l.split("\t")[1] for l in self.cfg.inbox.read_text().splitlines()]
        self.assertEqual(kinds, ["new-build", "fetched"])
        self.assertTrue(list(self.cfg.state_dir.glob("fetch-server-27111111.log")))


class TestWatch(unittest.TestCase):
    def setUp(self):
        self._t = tempfile.TemporaryDirectory()
        self.env = Env(Path(self._t.name))

    def tearDown(self):
        self._t.cleanup()

    def test_first_run_seeds_quietly(self):
        e = self.env
        e.run()
        self.assertEqual(e.inbox(), [])
        self.assertEqual(e.poster.sent, [])
        self.assertEqual(e.fetch.calls, [])
        st = e.state()
        self.assertEqual(st["apps"]["server"]["buildid"], "27094742")
        self.assertEqual(st["apps"]["client"]["buildid"], "27093864")

    def test_first_run_unknown_client_alerts(self):
        e = Env(Path(self._t.name) / "b", known=("server-27094742",))
        e.run()
        rows = e.inbox()
        self.assertEqual([(r[1], r[2], r[3]) for r in rows], [("new-build", "client", "27093864")])
        self.assertEqual(e.fetch.calls, [])

    def test_new_server_build_fetch_copy_alert_idempotent(self):
        e = self.env
        e.run()
        e.text = with_builds(HANDMADE, server="27111111")
        e.fetch.build = "27111111"
        e.run()
        rows = e.inbox()
        self.assertEqual([(r[1], r[2], r[3]) for r in rows], [("new-build", "server", "27111111"), ("fetched", "server", "27111111")])
        self.assertIn("was 27094742", rows[0][4])
        self.assertEqual(e.fetch.calls, [e.cfg.steam_dir / "server-27111111.partial"])
        inst = e.cfg.steam_dir / "server-27111111"
        self.assertTrue((inst / "enshrouded_server.exe").is_file())
        self.assertFalse((e.cfg.steam_dir / "server-27111111.partial").exists())
        out = e.cfg.binaries / "server-27111111"
        exe = out / "enshrouded_server.exe"
        self.assertEqual(exe.read_bytes(), b"MZ fake server exe")
        for f in (exe, out / "steam_api64.dll", out / "SOURCE.txt"):
            self.assertEqual(stat.S_IMODE(f.stat().st_mode) & 0o222, 0, f)
            self.assertEqual(stat.S_IMODE(f.stat().st_mode) & 0o111, 0, f)
        src = (out / "SOURCE.txt").read_text()
        self.assertIn("anonymous steamcmd, app 2278520", src)
        self.assertIn("never run", src)
        import hashlib
        self.assertIn(hashlib.sha256(b"MZ fake server exe").hexdigest(), src)
        self.assertEqual(len(e.poster.sent), 2)
        for p in e.poster.sent:
            self.assertEqual(p["allowed_mentions"], {"parse": []})
            self.assertNotIn("@", p["content"])
        self.assertIn("27111111", e.poster.sent[0]["content"])
        # again: nothing new, no second fetch
        e.run()
        e.run()
        self.assertEqual(len(e.inbox()), 2)
        self.assertEqual(len(e.poster.sent), 2)
        self.assertEqual(len(e.fetch.calls), 1)

    def new_build(self, build, program=None, unit='shift 2; exec "$@"'):
        """One poll that finds a new server build, with this after-fetch in the state dir. unit: a shell script for systemd-run; this one is done at once."""
        e = self.env
        if program is not None:
            e.cfg.after_fetch.write_text(program)
            e.cfg.after_fetch.chmod(0o755)
        e.cfg.after_unit = ("/bin/sh", "-c", unit, "systemd-run")
        e.text, e.fetch.build = with_builds(HANDMADE, server=build), build
        e.run()

    def handed(self):
        return [(r[1], r[3], r[4]) for r in self.env.inbox() if "handed" in r[1]]

    def test_a_fetched_build_is_handed_on_once(self):
        e = self.env
        e.run()
        self.new_build("27111111")  # no program, and none that comes later gets this one
        seen = e.cfg.state_dir / "seen"
        self.new_build("27222222", f"#!/bin/sh\necho \"$1 $2\" >> '{seen}'\necho one machine has it\n")
        self.assertEqual(self.handed(), [])
        e.run()
        self.assertEqual([x[:2] for x in self.handed()], [("handed-on", "27222222")])
        self.assertIn("ended with 0: one machine has it", self.handed()[0][2])
        e.run()
        self.assertEqual(len(self.handed()), 1)
        self.assertEqual(seen.read_text(), f"27222222 {e.cfg.steam_dir / 'server-27222222'}\n")
        self.assertEqual(e.state()["fetch"]["27222222"]["after"], "done")
        self.assertEqual(len(e.poster.sent), 5)  # two new builds, two fetches, and that

    def test_the_unit_of_after_fetch(self):
        """A name for each build, an end after its time, and no wait for it here."""
        e = self.env
        e.run()
        self.assertEqual(e.cfg.after_unit[:2], ("systemd-run", "--user"))
        self.new_build("27111111", "#!/bin/sh\n", unit=f'echo "$1 $2" > "{e.cfg.state_dir}/unit"')
        self.assertEqual((e.cfg.state_dir / "unit").read_text(), "--unit=kiln-after-fetch-27111111 --property=RuntimeMaxSec=2700\n")

    def test_polls_go_on_while_a_build_is_handed_on(self):
        """The next build is seen and told at once; it is handed on when the first one is through, or gave no answer."""
        e = self.env
        e.run()
        self.new_build("27111111", "#!/bin/sh\n", unit="exit 0")  # a unit that never says anything, as after a power cut
        self.new_build("27222222")
        self.assertEqual([r[3] for r in e.inbox() if r[1] == "fetched"], ["27111111", "27222222"])
        self.assertEqual((self.handed(), e.state()["fetch"]["27222222"]["after"]), ([], "due"))
        e.clock.t += timedelta(minutes=51)
        e.run()
        e.run()
        self.assertEqual([x[:2] for x in self.handed()], [("not-handed-on", "27111111"), ("handed-on", "27222222")])
        self.assertIn("gave no answer: it was ended after 45 min, or the machine was restarted", self.handed()[0][2])

    def test_a_build_that_nobody_took(self):
        e = self.env
        e.run()
        for build, program, unit, how in (("27111111", "#!/bin/sh\necho no room; exit 3\n", 'shift 2; exec "$@"', "ended with 3: no room"),
                                          ("27222222", "#!/nonexistent\n", 'shift 2; exec "$@"', "ended with 12"),   # 126 or 127, and other words: each shell its own
                                          ("27333333", "#!/bin/sh\n", "echo no such bus >&2; exit 1", "does not start: no such bus")):
            self.new_build(build, program, unit)
            e.run()
            got = self.handed()[-1]
            self.assertEqual(got[:2], ("not-handed-on", build))
            self.assertIn(how, got[2])
            self.assertIn("not tried again", got[2])
        e.run()
        self.assertEqual(len(self.handed()), 3)

    def test_a_poll_that_dies_in_it_does_not_begin_again(self):
        e = self.env
        e.run()
        with patch.object(sw.subprocess, "run", side_effect=KeyboardInterrupt), self.assertRaises(KeyboardInterrupt):
            self.new_build("27111111", "#!/bin/sh\n")
        self.assertEqual(e.state()["fetch"]["27111111"]["after"], "begun")
        e.run()
        self.assertEqual(self.handed(), [])

    def test_existing_install_only_copied(self):
        e = self.env
        e.run()
        inst = e.cfg.steam_dir / "server-27111111"
        FakeFetch("27111111")(inst, Path(self._t.name) / "x.log")
        e.text = with_builds(HANDMADE, server="27111111")
        e.run()
        self.assertEqual(e.fetch.calls, [])
        self.assertTrue((e.cfg.binaries / "server-27111111" / "enshrouded_server.exe").is_file())

    def test_new_client_build_alert_only(self):
        e = self.env
        e.run()
        e.text = with_builds(HANDMADE, client="27122222")
        e.run()
        rows = e.inbox()
        self.assertEqual([(r[1], r[2], r[3]) for r in rows], [("new-build", "client", "27122222")])
        self.assertIn("owner's PC", rows[0][4])
        self.assertEqual(e.fetch.calls, [])
        self.assertFalse((e.cfg.binaries / "client-27122222").exists())
        self.assertEqual(len(e.poster.sent), 1)

    def test_fetch_failures_bounded(self):
        e = self.env
        e.run()
        e.text = with_builds(HANDMADE, server="27111111")
        e.fetch = FakeFetch("27111111", fail=99)
        for _ in range(6):
            e.run()
        self.assertEqual(len(e.fetch.calls), e.cfg.max_fetch_attempts)
        kinds = [r[1] for r in e.inbox()]
        self.assertEqual(kinds, ["new-build", "fetch-failed"])
        self.assertIn("No connection", e.inbox()[1][4])
        self.assertFalse((e.cfg.binaries / "server-27111111").exists())
        # a human asks for another round
        e.fetch.fail = 0
        e.run(retry_fetch=True)
        self.assertEqual([r[1] for r in e.inbox()][-1], "fetched")

    def test_fetch_held_on_low_disk(self):
        e = self.env
        e.run()
        e.text = with_builds(HANDMADE, server="27111111")
        e.fetch.build = "27111111"
        e.free = 12 * GIB
        e.run()
        e.run()
        self.assertEqual(e.fetch.calls, [])
        self.assertEqual([r[1] for r in e.inbox()], ["new-build", "fetch-held"])
        self.assertIn("GiB free", e.inbox()[1][4])
        e.free = 100 * GIB
        e.run()
        self.assertEqual([r[1] for r in e.inbox()], ["new-build", "fetch-held", "fetched"])

    def test_stale_partial_is_reused(self):
        e = self.env
        e.run()
        old = e.cfg.steam_dir / "server-27100000.partial"
        old.mkdir(parents=True)
        (old / "enshrouded_server_000.dat").write_bytes(b"x" * 100)
        e.text = with_builds(HANDMADE, server="27111111")
        e.fetch.build = "27111111"
        e.run()
        new = e.cfg.steam_dir / "server-27111111.partial"
        self.assertEqual(e.fetch.calls, [new])
        self.assertFalse(old.exists())
        self.assertTrue((e.cfg.steam_dir / "server-27111111" / "enshrouded_server_000.dat").is_file())

    def test_fetch_got_newer_build(self):
        e = self.env
        e.run()
        e.text = with_builds(HANDMADE, server="27111111")
        e.fetch.build = "27133333"  # Steam moved on while downloading
        e.run()
        self.assertTrue((e.cfg.binaries / "server-27133333" / "enshrouded_server.exe").is_file())
        self.assertFalse((e.cfg.binaries / "server-27111111").exists())
        last = e.inbox()[-1]
        self.assertEqual((last[1], last[3]), ("fetched", "27133333"))
        self.assertIn("27111111", last[4])

    def test_poll_failure_streak_alerts_once_then_recovers(self):
        e = self.env
        e.run()
        e.text = sw.QueryError("steamcmd timed out after 180 s")
        for _ in range(e.cfg.fail_alert_after + 3):
            e.run()
        rows = e.inbox()
        self.assertEqual([(r[1], r[2]) for r in rows], [("watch-failing", "server"), ("watch-failing", "client")])
        self.assertIn("timed out", rows[0][4])
        e.text = HANDMADE
        e.run()
        self.assertEqual([r[1] for r in e.inbox()][-2:], ["watch-ok", "watch-ok"])
        self.assertEqual(e.fetch.calls, [])

    def test_one_side_unreadable(self):
        e = self.env
        e.run()
        e.text = with_builds(HANDMADE, server="27111111").split('[0mAppID : 1203620')[0]
        e.fetch.build = "27111111"
        e.run()
        self.assertEqual([r[1] for r in e.inbox()], ["new-build", "fetched"])
        self.assertEqual(e.state()["apps"]["client"]["buildid"], "27093864")
        self.assertEqual(e.state()["apps"]["client"]["fail_streak"], 1)

    def test_discord_retry_then_give_up(self):
        e = self.env
        e.run()
        e.poster = FakePoster([(False, True, "HTTP 429")] * 2)
        e.text = with_builds(HANDMADE, client="27122222")
        e.run()
        self.assertEqual(e.poster.sent, [])
        self.assertEqual(len(e.state()["outbox"]), 1)
        e.run()
        e.run()
        self.assertEqual(len(e.poster.sent), 1)
        self.assertEqual(e.state()["outbox"], [])
        self.assertEqual(len(e.inbox()), 1)  # the inbox line is written once
        e.poster = FakePoster([(False, False, "HTTP 403")] * 100)
        e.text = with_builds(HANDMADE, client="27144444")
        for _ in range(e.cfg.max_post_attempts + 3):
            e.run()
        self.assertEqual(e.state()["outbox"], [])
        self.assertIn("gave up", e.cfg.log_file.read_text())

    def test_discord_off_and_dry(self):
        e = self.env
        e.cfg.discord = "dry"
        e.run()
        e.text = with_builds(HANDMADE, client="27122222")
        e.run()
        self.assertEqual(e.poster.sent, [])
        dry = [json.loads(l) for l in e.cfg.discord_dry_file.read_text().splitlines()]
        self.assertEqual(dry[0]["channel"], "1572484408068542494")
        self.assertEqual(dry[0]["payload"]["allowed_mentions"], {"parse": []})
        e.cfg.discord = "off"
        e.text = with_builds(HANDMADE, client="27155555")
        e.run()
        self.assertEqual(e.state()["outbox"], [])
        self.assertEqual(len(e.inbox()), 2)

    def test_dry_run_writes_nothing(self):
        e = self.env
        e.text = with_builds(HANDMADE, server="27111111")
        rep = e.run(dry_run=True)
        self.assertEqual(sorted(p.name for p in e.root.rglob("*") if p.is_file()), ["enshrouded.exe", "enshrouded_server.exe"])
        self.assertEqual(e.fetch.calls, [])
        self.assertEqual(e.poster.sent, [])
        self.assertEqual(rep.builds["server"].buildid, "27111111")
        self.assertTrue(any("would fetch" in l for l in rep.lines), rep.lines)

    def test_lock_held_skips(self):
        e = self.env
        e.cfg.state_dir.mkdir(parents=True)
        with sw.Lock(e.cfg.lock_file) as got:
            self.assertTrue(got)
            rep = e.run()
        self.assertTrue(rep.skipped)
        self.assertEqual(e.query_calls, 0)

    def test_bounded_log_and_state(self):
        e = self.env
        e.cfg.log_max_bytes = 2000
        for i in range(60):
            e.text = with_builds(HANDMADE, client=str(27200000 + i))
            e.run()
        self.assertLessEqual(e.cfg.log_file.stat().st_size, 2000 + 500)
        self.assertTrue(e.cfg.log_file.with_name("watch.log.1").exists())
        self.assertFalse(e.cfg.log_file.with_name("watch.log.2").exists())
        self.assertLessEqual(len(e.state()["outbox"]), e.cfg.max_outbox)

    def test_corrupt_state_is_kept_aside(self):
        e = self.env
        e.cfg.state_dir.mkdir(parents=True)
        e.cfg.state_file.write_text("{not json")
        e.run()
        self.assertTrue(list(e.cfg.state_dir.glob("state.json.bad-*")))
        self.assertEqual(e.state()["apps"]["server"]["buildid"], "27094742")


class TestReviewSafety(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.env = Env(Path(self.tmp.name))

    def test_guard_never_resolves_forbidden_directories(self):
        original = Path.resolve
        forbidden = Path.home() / ".local/share/Steam"

        def resolve(path, *args, **kwargs):
            if path == forbidden or forbidden in path.parents:
                self.fail("guard probed a forbidden Steam directory")
            return original(path, *args, **kwargs)

        with patch.object(Path, "resolve", resolve):
            self.env.cfg.check()

    def test_all_config_paths_reject_owner_steam(self):
        for name in ("steam_home", "steam_dir", "binaries", "state_dir", "inbox", "token_file"):
            with self.subTest(name=name):
                cfg = sw.Config.for_root(self.env.root)
                setattr(cfg, name, Path.home() / ".local/share/Steam/forbidden")
                with self.assertRaises(sw.ConfigError):
                    cfg.check()

    def test_private_home_symlink_cannot_escape(self):
        (self.env.cfg.steam_home / ".steam").symlink_to(Path.home() / ".local/share/Steam")
        with self.assertRaises(sw.ConfigError):
            self.env.cfg.check()

    def test_build_ids_are_ascii_digits_only(self):
        for bid in ("²", "٢٧١١١١١١", "27111111/../../other"):
            with self.subTest(bid=bid):
                got = sw.read_builds(with_builds(HANDMADE, server=bid))["server"]
                self.assertIsNone(got.buildid)
                self.assertTrue(got.error)
        self.assertIsNone(sw.manifest_buildid('"AppState" { "buildid" "٢٧١١١١١١" }'))

    def test_untrusted_numeric_fields_do_not_crash(self):
        for old, new in (("1796292290", "²"), ("8104153167", "²"), ("1796292290", "99999999999999")):
            with self.subTest(value=new, field=old):
                got = sw.read_builds(HANDMADE.replace(old, new))["server"]
                self.assertIsNone(got.error)
                if old == "1796292290":
                    self.assertIsNone(got.timeupdated)

    def test_vdf_accepts_other_ascii_whitespace(self):
        text = HANDMADE.replace('"depots"', '\f"depots"', 1)
        self.assertEqual(sw.read_builds(text)["server"].buildid, "27094742")

    def test_cached_build_id_is_validated_before_paths(self):
        e = self.env
        e.cfg.state_dir.mkdir(parents=True)
        state = sw.new_state()
        state["apps"]["server"] = {"buildid": "27111111/not-digits"}
        e.cfg.state_file.write_text(json.dumps(state))
        e.text = sw.QueryError("offline")
        e.run()
        self.assertEqual(e.fetch.calls, [])
        self.assertIsNone(e.state()["apps"]["server"]["buildid"])

    def test_dry_cli_ignores_save_raw(self):
        e = self.env
        e.cfg.inbox.parent.mkdir(parents=True)
        e.cfg.inbox.write_text("sentinel\n")

        def query(cfg, args, timeout, out):
            out.write(HANDMADE.encode())
            return 0

        with patch.object(sw, "run_steamcmd", side_effect=query), contextlib.redirect_stdout(io.StringIO()):
            self.assertEqual(sw.main(["--root", str(e.root), "--dry-run", "--save-raw", str(e.cfg.inbox)]), 0)
        self.assertEqual(e.cfg.inbox.read_text(), "sentinel\n")
        self.assertFalse(e.cfg.state_file.exists())

    def test_fixture_cli_cannot_post_or_write_real_inbox(self):
        e = self.env
        e.cfg.inbox.parent.mkdir(parents=True)
        e.cfg.inbox.write_text("sentinel\n")
        args = ["--root", str(e.root / "scratch"), "--fixture", str(FIX / "handmade-app_info_print.txt")]
        with patch.object(sw, "DEFAULT_ROOT", e.root), patch.object(sw, "post_discord") as post:
            with contextlib.redirect_stderr(io.StringIO()):
                self.assertEqual(sw.main(args + ["--inbox", str(e.cfg.inbox)]), 2)
            with contextlib.redirect_stdout(io.StringIO()):
                self.assertEqual(sw.main(args), 0)
            post.assert_not_called()
        self.assertEqual(e.cfg.inbox.read_text(), "sentinel\n")
        scratch = sw.Config.for_root(e.root / "scratch")
        self.assertTrue(scratch.discord_dry_file.exists())
        self.assertFalse(scratch.steam_dir.exists())

    def test_incomplete_manifest_is_not_an_install(self):
        e = self.env
        e.run()
        inst = e.cfg.steam_dir / "server-27111111"
        FakeFetch("27111111")(inst, e.root / "incomplete.log")
        manifest = inst / "steamapps/appmanifest_2278520.acf"
        manifest.write_text(manifest.read_text().replace('"StateFlags" "4"', '"StateFlags" "6"'))
        e.text = with_builds(HANDMADE, server="27111111")
        e.fetch = FakeFetch("27111111", fail=99)
        e.run()
        self.assertFalse((e.cfg.binaries / "server-27111111").exists())
        self.assertEqual(len(e.fetch.calls), 1)

    def test_partial_bytes_cannot_bypass_space_guard(self):
        e = self.env
        e.run()
        partial = e.cfg.steam_dir / "server-27111111.partial"
        partial.mkdir(parents=True)
        with open(partial / "stale-sparse-data", "wb") as f:
            f.truncate(20 * GIB)
        e.text = with_builds(HANDMADE, server="27111111")
        e.fetch.build = "27111111"
        e.free = 6 * GIB
        e.run()
        self.assertEqual(e.fetch.calls, [])
        self.assertEqual(e.state()["fetch"]["27111111"]["status"], "held")

    def test_binary_copy_preserves_reserve_and_retries(self):
        e = self.env
        e.run()
        inst = e.cfg.steam_dir / "server-27111111"
        FakeFetch("27111111")(inst, e.root / "install.log")
        e.text = with_builds(HANDMADE, server="27111111")
        e.free = e.cfg.reserve_bytes
        e.run()
        self.assertFalse((e.cfg.binaries / "server-27111111").exists())
        self.assertEqual(e.fetch.calls, [])
        e.free += GIB
        e.run()
        self.assertTrue((e.cfg.binaries / "server-27111111/SOURCE.txt").is_file())
        self.assertEqual(e.fetch.calls, [])

    def test_crash_between_inbox_and_state_does_not_repeat_alert(self):
        e = self.env
        e.run()
        e.text = with_builds(HANDMADE, client="27122222")
        original = sw.write_atomic

        def crash(path, text):
            if path == e.cfg.state_file and e.cfg.inbox.exists():
                raise OSError("simulated crash after inbox fsync")
            return original(path, text)

        with patch.object(sw, "write_atomic", side_effect=crash), self.assertRaises(OSError):
            e.run()
        e.run()
        self.assertEqual(len(e.inbox()), 1)
        self.assertEqual(len(e.poster.sent), 1)

    def test_crash_after_post_reuses_discord_nonce(self):
        e = self.env
        e.run()
        e.text = with_builds(HANDMADE, client="27122222")
        original = sw.write_atomic

        def crash(path, text):
            if path == e.cfg.state_file and e.poster.sent:
                raise OSError("simulated crash after Discord acknowledged")
            return original(path, text)

        with patch.object(sw, "write_atomic", side_effect=crash), self.assertRaises(OSError):
            e.run()
        e.run()
        first, retry = e.poster.sent
        self.assertTrue(first.get("enforce_nonce"))
        self.assertEqual(first["nonce"], retry["nonce"])
        self.assertLessEqual(len(first["nonce"]), 25)
        self.assertEqual(len(e.inbox()), 1)

    def test_dry_query_does_not_modify_shared_steam_home(self):
        e = self.env
        cache = e.cfg.steam_home / ".steam/appcache"
        cache.mkdir(parents=True)
        (cache / "appinfo.vdf").write_bytes(b"shared cache")

        def query(cfg, args, timeout, out):
            self.assertNotEqual(cfg.steam_home, e.cfg.steam_home)
            out.write(HANDMADE.encode())
            return 0

        with patch.object(sw, "run_steamcmd", side_effect=query), contextlib.redirect_stdout(io.StringIO()):
            sw.Watcher(e.cfg).run(dry_run=True)
        self.assertEqual((cache / "appinfo.vdf").read_bytes(), b"shared cache")

    def test_nested_output_symlink_cannot_reach_steam(self):
        e = self.env
        e.cfg.state_dir.mkdir(parents=True)
        (e.cfg.state_dir / "watch.log").symlink_to(Path.home() / ".local/share/Steam/forbidden")
        with self.assertRaises(sw.ConfigError):
            e.cfg.check()

    def test_empty_existing_binary_directory_is_published_atomically(self):
        e = self.env
        e.run()
        out = e.cfg.binaries / "server-27111111"
        out.mkdir()
        e.text = with_builds(HANDMADE, server="27111111")
        e.fetch.build = "27111111"
        original = os.replace

        def crash_after_first_file(src, dst):
            result = original(src, dst)
            if Path(dst) == out / sw.SERVER.exe:
                raise OSError("simulated crash while merging files")
            return result

        with patch.object(sw.os, "replace", side_effect=crash_after_first_file):
            e.run()
        self.assertTrue((out / sw.SERVER.exe).is_file())
        self.assertTrue((out / "SOURCE.txt").is_file())
        self.assertTrue((out / "steam_api64.dll").is_file())

    def test_crash_after_binary_publish_recovers_fetched_alert(self):
        e = self.env
        e.run()
        e.text = with_builds(HANDMADE, server="27111111")
        e.fetch.build = "27111111"
        original = sw.Watcher.copy_binaries

        def crash(watcher, *args):
            original(watcher, *args)
            raise OSError("simulated crash just after publishing binaries")

        with patch.object(sw.Watcher, "copy_binaries", crash):
            e.run()
        e.run()
        self.assertEqual([r[1] for r in e.inbox()], ["new-build", "fetched"])
        self.assertEqual(len(e.fetch.calls), 1)

    def test_newer_install_held_before_copy_is_not_downloaded_again(self):
        e = self.env
        e.run()
        e.text = with_builds(HANDMADE, server="27111111")
        e.fetch.build = "27133333"
        original = e.fetch

        def fetch(target, log):
            original(target, log)
            e.free = e.cfg.reserve_bytes

        e.fetch = fetch
        e.run()
        self.assertEqual(len(original.calls), 1)
        e.free = 100 * GIB
        e.run()
        self.assertEqual(len(original.calls), 1)
        self.assertTrue((e.cfg.binaries / "server-27133333/SOURCE.txt").exists())

    def test_binary_files_are_synced_before_publish(self):
        e = self.env
        inst = e.cfg.steam_dir / "server-27111111"
        FakeFetch("27111111")(inst, e.root / "install.log")
        synced = set()
        fsync, rename = os.fsync, os.replace

        def sync(fd):
            synced.add(Path(os.readlink(f"/proc/self/fd/{fd}")).name)
            fsync(fd)

        def publish(src, dst):
            if Path(dst) == e.cfg.binaries / "server-27111111":
                self.assertTrue({sw.SERVER.exe, "steam_api64.dll", "SOURCE.txt"} <= synced)
            return rename(src, dst)

        with patch.object(sw.os, "fsync", side_effect=sync), patch.object(sw.os, "replace", side_effect=publish):
            sw.Watcher(e.cfg).copy_binaries(inst, "27111111", "27111111", e.root / "install.log")

    def test_invalid_discord_header_never_exposes_token(self):
        def bad_header(req, timeout):
            raise ValueError("Invalid header value b'Bot SECRET-TOKEN'")

        ok, _, detail = sw.post_discord("SECRET-TOKEN", sw.CHANNEL, sw.discord_payload("x"), urlopen=bad_header)
        self.assertFalse(ok)
        self.assertNotIn("SECRET", detail)


class TestUnits(unittest.TestCase):
    def read(self, name):
        sections, cur = {}, None
        for l in (HERE / "systemd" / name).read_text().splitlines():
            l = l.strip()
            if not l or l.startswith("#"):
                continue
            if l.startswith("["):
                cur = sections.setdefault(l.strip("[]"), {})
            else:
                k, v = l.split("=", 1)
                cur[k] = v
        return sections

    def test_timer(self):
        t = self.read("kiln-steam-watch.timer")
        secs = sw.parse_seconds(t["Timer"]["OnUnitInactiveSec"])
        self.assertTrue(120 <= secs <= 180, secs)
        self.assertEqual(t["Install"]["WantedBy"], "timers.target")

    def test_timer_rearms_after_a_long_download(self):
        timer = self.read("kiln-steam-watch.timer")["Timer"]
        self.assertEqual(sw.parse_seconds(timer.get("OnUnitInactiveSec", "")), 150)
        self.assertNotIn("OnUnitActiveSec", timer)

    def test_service(self):
        s = self.read("kiln-steam-watch.service")["Service"]
        self.assertEqual(s["Type"], "oneshot")
        self.assertIn("steam_watch.py poll", s["ExecStart"])
        self.assertIn("-I", s["ExecStart"].split())
        self.assertNotIn("Install", self.read("kiln-steam-watch.service"))


if __name__ == "__main__":
    unittest.main()
