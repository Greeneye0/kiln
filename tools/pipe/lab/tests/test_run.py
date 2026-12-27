# SPDX-License-Identifier: MIT
"""The whole way with the fake server: every verdict, second tries, judging again, and what the engine is told."""
import json
import os
from pathlib import Path
import signal
import unittest
from unittest import mock

import world
from world import HITS, SHORT, STAMP, plain, put
import formats
from lab import parts, run as runner


class Runs(world.Running):
    # ---- the six verdicts ----
    def test_pass(self):
        r, said = self.lab(HITS)
        self.assertEqual((r["verdict"], r["exit"], r["tries"]), ("PASS", 0, []), said)
        self.assertEqual([f["ok"] for f in r["facts"] + r["controls"]], [True] * 3)
        self.assertEqual(r["tests"]["run"], 3)
        self.assertEqual(set(r["parts"]), {"game", "wine", "prefix", "runtime", "labmods/lab-agent"})
        self.assertGreater(r["health"]["starts"][0]["up_s"], 0)
        self.assertGreater(r["peak_mb"], 0)
        e = Path(r["evidence"])
        self.assertTrue(all((e / x).is_file() for x in ("record.json", "boot-1/kiln.log", "boot-1/game.log", "boot-1/events.jsonl", "boot-1/capabilities.json",
                                                        "scenario/scenario.toml")))
        hit = next(x for x in json.loads((e / "record.json").read_text())["events"] if x["event"] == "hit.done")
        self.assertTrue(hit["step"] and hit["start"] == 1 and hit["from"] == "agent")

    def test_fail_twice(self):
        r, said = self.lab(SHORT, lose=1)
        self.assertEqual((r["verdict"], r["exit"], [t["verdict"] for t in r["tries"]]), ("FAIL", 1, ["FAIL"]), said)
        self.assertIn("three blows hit three times", r["message"])
        self.assertEqual((r["findings"][0]["file"], r["findings"][0]["test"]), ("labs/combat.hits/scenario.toml", "three blows hit three times"))
        self.assertIn("[[fact]]", (self.repo / r["findings"][0]["file"]).read_text().splitlines()[r["findings"][0]["line"] - 1])

    def test_red_and_then_green_is_no_green(self):
        r, said = self.lab(SHORT, lose=1, flaky=str(self.tmp / "once"))
        self.assertEqual((r["verdict"], r["exit"], r["tries"][0]["verdict"]), ("UNSURE", 2, "FAIL"), said)
        self.assertIn("hits(dummy)", r["message"])

    def test_once_leaves_the_second_try_to_the_caller(self):
        r, _ = self.lab(SHORT, "--once", lose=1)
        self.assertEqual((r["verdict"], r["tries"]), ("FAIL", []))

    def test_a_control_that_does_not_hold(self):
        r, said = self.lab(SHORT, never=True)
        self.assertEqual(r["verdict"], "UNSURE", said)
        self.assertIn("three blows were made", r["message"])

    def test_broken(self):
        r, said = self.lab(HITS, refuses=["swing"])
        self.assertEqual((r["verdict"], r["exit"], r["tries"]), ("BROKEN", 4, []), said)
        self.assertIn("swing", r["message"])

    def test_a_scenario_with_a_mistake_starts_nothing(self):
        self.scenario(HITS.replace("times = 3", "tims = 3"))
        code, said = self.pipe("run")
        self.assertEqual((code, self.runs.exists()), (4, False), said)
        self.assertIn("tims", said)

    def test_stopped(self):
        self.scenario(HITS.replace("[[fact]]", '[[step]]\ndo = "pause"\nseconds = 15\nwhy = "to be stopped"\n[[fact]]', 1))
        p, log = self.process("run")
        self.until(lambda: "swing" in self.record_of_events(), "the blows")
        p.send_signal(signal.SIGINT)
        self.assertEqual(p.wait(20), 5, log.read_text())
        r = self.result()
        self.assertEqual((r["verdict"], r["tries"]), ("STOPPED", []))

    # ---- INFRA ----
    def test_a_changed_byte_in_a_part_is_seen_before_the_start(self):
        exe = self.games / "part/game/1000/files/enshrouded_server.kfc"
        os.chmod(exe, 0o644)
        with open(exe, "r+b") as f:
            f.write(b"T")
        r, said = self.lab(HITS)
        self.assertEqual((r["verdict"], r["exit"]), ("INFRA", 3), said)
        self.assertIn("enshrouded_server.kfc has changed", r["message"])
        self.assertIn("before the start", r["message"])
        self.assertFalse((Path(r["evidence"]) / "boot-1").exists())  # nothing was started
        self.assertEqual(r["health"].get("starts"), None)

    def test_a_write_through_a_link_is_seen_after_the_stop(self):
        r, said = self.lab(HITS, writes="steam_api64.dll")
        self.assertEqual(r["verdict"], "INFRA", said)
        self.assertIn("steam_api64.dll", r["message"])
        self.assertIn("after the stop", r["message"])

    def test_the_wrong_kiln_is_a_mix_up(self):
        r, said = self.lab(HITS, stamp="Kiln 0.1.9")
        self.assertEqual(r["verdict"], "INFRA", said)
        self.assertIn(STAMP, r["message"])

    def test_a_server_that_does_not_say_what_it_is(self):
        r, said = self.lab(HITS, stamp="Something else")
        self.assertEqual(r["verdict"], "INFRA", said)
        self.assertIn("nobody can say what ran", r["message"])

    def test_killed_from_outside(self):
        r, said = self.lab(HITS, killed="swing")
        self.assertEqual(r["verdict"], "INFRA", said)
        self.assertLess(r["wall_s"], 10)

    def test_a_port_that_cannot_be_opened(self):
        r, said = self.lab(HITS, port_taken=True)
        self.assertEqual(r["verdict"], "INFRA", said)
        self.assertIn("port", r["message"])

    def test_a_missing_part(self):
        self.pipe("part", "drop", "prefix/p1")
        self.scenario(HITS)
        code, said = self.pipe("run")
        self.assertEqual(code, 3)
        self.assertIn("prefix", said)

    def test_the_wine_is_the_server_images(self):
        have, prefix = parts.Parts(self.store), self.tmp / "made/prefix"
        wine = self.tmp / "made/ge"
        put(wine / "bin/wine", '#!/bin/sh\n[ "$WINEFSYNC$PROTON_DISABLE_LSTEAMCLIENT" = 11 ] && echo "wineserver: fsync: up and running." >&2\nexec "$@"\n', 0o755)
        put(wine / "bin/wineserver", "#!/bin/sh\nexit 0\n", 0o755)
        digest = have.add("wine", "GE-1", wine).digest
        self.scenario(SHORT)
        self.assertIn("several parts of the kind wine", self.pipe("run")[1])
        put(self.repo / "docker/server/Dockerfile", "FROM x\nARG GE_PROTON_TAG=GE-1\nARG GE_PROTON_ARCHIVE=GE-1.tar.gz\n")
        code, said = self.pipe("run", "--prefix", "p1")  # it was made with the other Wine
        self.assertEqual(code, 3)
        self.assertIn("no part prefix/p1 made with wine/GE-1", said)
        self.assertIn("--fact wine=GE-1", said)
        have.add("prefix", "p2", prefix, dict(wine="GE-1"))
        for wine, want, fsync in ((None, "GE-1", True), ("fake-1", "fake-1", False)):
            with self.subTest(wine), mock.patch.dict(os.environ, {"KILN_LAB_WINE": wine} if wine else {}):
                old = set(self.runs.glob("lab-*"))
                code, said = self.pipe("run")
                self.assertEqual(code, 0, said)
                r = json.loads(next((set(self.runs.glob("lab-*")) - old).pop().glob("*/result.json")).read_text())
                self.assertEqual((r["parts"]["wine"].split()[0], r["health"]["fsync"]), (want, fsync))
        with mock.patch.dict(os.environ, KILN_LAB_WINE=digest[0]):  # a short name, as 9 is, is no beginning of a hash
            code, said = self.pipe("run")
        self.assertEqual(code, 3)
        self.assertIn(f"no part wine/{digest[0]}; it has GE-1, fake-1", said)

    def test_bots_need_the_lab_tools(self):
        put(self.tmp / "plain/dinput8.dll", "kiln\n")
        put(self.tmp / "plain/kiln/kiln.json", "{}")
        r, said = self.lab(HITS, "--runtime", str(self.tmp / "plain"))
        self.assertEqual(r["verdict"], "INFRA", said)
        self.assertIn("kiln-labbot.dll", r["message"])
        put(self.tmp / "plain/kiln/services/kiln-world.dll", f"MZ\0{STAMP.removeprefix('Kiln ')}\0")
        put(self.tmp / "other/kiln/services/kiln-labbot.dll", "MZ\x000.2.0-fake+20260102.1234567\0")
        code, said = self.pipe("run", "--runtime", str(self.tmp / "plain"), "--tools", str(self.tmp / "other"))
        self.assertEqual(code, 3, said)
        self.assertIn("is of the build 0.2.0-fake+20260102.1234567, and this Kiln is 0.2.0-fake+20260101.abcdef1", said)
        put(self.tmp / "tools/kiln/services/kiln-labbot.dll", f"MZ\0{STAMP.removeprefix('Kiln ')}\0")
        self.assertEqual(self.pipe("part", "add", "tools/t1", self.tmp / "tools")[0], 0)
        for tools in ("t1", self.tmp / "tools"):  # a part, or a folder that becomes one
            code, said = self.pipe("run", "--runtime", self.tmp / "plain", "--tools", tools)
            self.assertEqual(code, 0, said)

    def test_a_kiln_that_ran_already_is_no_fresh_one(self):
        """Its settings and its world would be in every lab."""
        put(self.tmp / "used/dinput8.dll", "kiln\n")
        put(self.tmp / "used/kiln/logs/kiln.log", "")
        self.scenario(HITS)
        for args in (["run", "--runtime", self.tmp / "used"], ["part", "add", "runtime/used", self.tmp / "used"]):
            code, said = self.pipe(*args)
            self.assertEqual(code, 4, said)
            self.assertIn("kiln/logs", said)
        self.assertIn("no such folder", self.pipe("run", "--tools", self.tmp / "nowhere")[1])

    def test_a_fault_of_the_runner_is_no_red(self):
        """Python ends with 1 when it gives up, and 1 is what says that Kiln is broken."""
        self.scenario(HITS)
        with mock.patch.object(runner, "run_all", side_effect=OSError(5, "Input/output error")):
            code, said = self.pipe("run")
        self.assertEqual(code, 3, said)
        self.assertIn("INFRA: the lab runner itself failed", said)
        self.scenario(plain())
        real = runner.one_run
        with mock.patch.object(runner, "one_run", side_effect=lambda s, *a: 1 / 0 if s.id == "combat.hits" else real(s, *a)):
            code, said = self.pipe("run")
        self.assertEqual(code, 3, said)
        self.assertRegex(said, r"(?m)^PASS +plain\.start")  # the other scenario keeps its result

    def test_no_more_servers_than_the_machine_has_room_for(self):
        self.scenario(HITS)
        with mock.patch.dict(os.environ, PIPE_CORES="6"), mock.patch.object(runner, "run_all", side_effect=OSError) as f:
            for side, want in ((None, 2), ("1", 1), ("9", 2)):
                self.pipe("run", *(["--side", side] if side else []))
                self.assertEqual(f.call_args.args[1].room.slots, want)

    # ---- judging again ----
    def test_evidence_can_be_judged_again(self):
        r, _ = self.lab(SHORT, "--once", lose=1)
        code, said = self.pipe("judge", r["evidence"])
        self.assertEqual((code, "hits(dummy)" in said), (1, True), said)
        other = put(self.tmp / "other/combat.hits/scenario.toml", SHORT.replace("hits(dummy) == 3", "hits(dummy) == 2")).parent
        self.assertEqual(self.pipe("judge", r["evidence"], "--with", other)[0], 0)
        self.assertEqual(self.pipe("judge", self.tmp)[0], 4)
        put(other / "scenario.toml", SHORT.replace("hits(dummy) == 3", "hits(dumy) == 3"))  # a typo is a mistake, not "not seen"
        code, said = self.pipe("judge", r["evidence"], "--with", other)
        self.assertEqual((code, "dummy" in said), (4, True), said)
        Path(r["evidence"], "record.json").write_text("{")
        self.assertEqual(self.pipe("judge", r["evidence"])[0], 3)

    def test_the_result_in_plain_words(self):
        r, said = self.lab(SHORT, "--once", lose=1)
        self.assertIn("Kiln is broken here", said)
        self.assertRegex(said, r"what is asked: labs/combat\.hits/scenario\.toml:\d+")
        self.assertIn("the code it is about: native/services/combat/**", said)
        self.scenario(HITS, die=["swing", 1])
        self.assertIn("says nothing about Kiln", self.pipe("run")[1])
        self.scenario(HITS)
        self.assertNotIn("what is asked", self.pipe("run")[1])

    # ---- as a step of the engine ----
    def test_the_report_for_the_engine(self):
        self.scenario(SHORT, lose=1)
        os.environ["PIPE_REPORT"] = str(self.tmp / "report.json")
        try:
            code, said = self.pipe("run", "combat.hits")
        finally:
            del os.environ["PIPE_REPORT"]
        got = formats.read_report(str(self.tmp / "report.json"))
        self.assertEqual((code, got["verdict"], [f["ok"] for f in got["facts"]]), (1, "FAIL", [False, True]), said)
        self.assertEqual(len(list(self.runs.glob("lab-*/*/try-*"))), 1)  # the second try is the engine's
        self.assertTrue(Path(got["evidence"]).is_dir())

    def test_a_lab_step_finds_the_parts_and_leaves_its_evidence_as_outputs(self):
        self.scenario(SHORT)
        out, tmp, report = self.tmp / "out", self.tmp / "step-tmp", self.tmp / "report.json"
        out.mkdir(), tmp.mkdir()
        step = dict(PIPE_PARTS=str(self.store / "part"), PIPE_STORE=str(self.tmp / "nowhere"), PIPE_OUT=str(out), TMPDIR=str(tmp), PIPE_REPORT=str(report))
        with mock.patch.dict(os.environ, step):
            code, said = self.pipe("run", "combat.hits")
        self.assertEqual(code, 0, said)
        self.assertTrue((out / "lab/combat.hits/try-1/evidence/boot-1/kiln.log").is_file())
        self.assertEqual(sorted(p.name for p in out.iterdir()), ["lab"])
        self.assertFalse(self.runs.exists())
        self.assertIn("lab/", formats.read_report(str(report))["evidence"])
        with mock.patch.dict(os.environ, {**step, "PIPE_PARTS": str(self.store)}):
            self.assertEqual(self.pipe("run", "combat.hits")[0], 4)


if __name__ == "__main__":
    unittest.main()
