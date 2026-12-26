# SPDX-License-Identifier: MIT
"""The smoke set on several builds of the game at once, and the table that says what a new build broke."""
import json
import os
import shutil
import subprocess
import unittest

import world
from lab import parts, run as runner, scenario as scenarios
from world import HITS, SHORT, plain


class Table(world.Running):
    def newer(self, n=2000, **faults):
        """Another build of the game, which has these faults (fake_server.py)."""
        folder = shutil.copytree(self.tmp / "made/game", self.tmp / f"made/game-{n}")
        world.put(folder / "enshrouded_server.kfc", f"the data of {n}\n")
        world.put(folder / "fake-game.json", json.dumps(dict(image=f"{n:064x}", **faults)))
        return parts.Parts(self.store).add("game", str(n), folder, dict(exe_sha256=f"{n:064x}"))

    def smoke(self, text):
        return text.replace('level   = "server"', 'smoke   = true\nlevel   = "server"')

    def table(self):
        return next(self.runs.glob("lab-*/games.txt")).read_text().splitlines()

    def test_two_builds_side_by_side(self):
        """The new build loses hits and has a capability row less. The table names both, and what works on both is no line in it."""
        self.newer(lose=1, row_off="stand.in_007", errors=["the hook at 0x7ff612 does not fit"])
        self.scenario(self.smoke(SHORT))
        self.scenario(self.smoke(plain()))
        self.scenario(plain("not.in-the-set"))
        code, said = self.pipe("run", "--set", "smoke", "--game", "old,new", "--once")
        self.assertEqual(code, 1, said)
        got = {p.parent.name: json.loads(p.read_text()) for p in self.runs.glob("lab-*/*/result.json")}
        self.assertEqual({n: (r["verdict"], r["parts"]["game"].split()[0]) for n, r in got.items()},
                         {"combat.hits@1000": ("PASS", "1000"), "combat.hits@2000": ("FAIL", "2000"), "plain.start@1000": ("PASS", "1000"),
                          "plain.start@2000": ("PASS", "2000")})
        self.found = list(got.values())
        self.assertEqual(got["combat.hits@2000"]["again"], "pipe lab run combat.hits --game 2000")
        t = self.table()
        self.assertEqual([x.split() for x in t[:3]], [["1000", "2000"], ["combat.hits", "PASS", "FAIL"], ["plain.start", "PASS", "PASS"]])
        self.assertIn("three blows hit three times", "\n".join(t[3:]))
        self.assertIn("capability rows that are on with 1000 and not with 2000: 1", t)
        self.assertIn("    stand.in_007 is unavailable: switched off", t)
        self.assertEqual(t[-2], "error lines of Kiln that only 2000 has: 1")
        self.assertIn("the hook at 0x7ff612 does not fit", t[-1])
        self.assertNotIn("plain.start on 2000", "\n".join(t))
        self.assertIn("\n".join(t), said)
        began, ended = ({n: json.loads((next(self.runs.glob(f"lab-*/{n}/try-1/evidence/record.json"))).read_text())["events"][i]["utc"] for n in got} for i in (0, -1))
        self.assertLess(began["combat.hits@2000"], ended["combat.hits@1000"])  # at the same time, not one after the other

    def test_the_same_on_both(self):
        self.newer()
        self.scenario(HITS)
        code, said = self.pipe("run", "--game", "1000,2000")
        self.assertEqual(code, 0, said)
        self.assertEqual(self.table()[-1], "every lab says on 2000 what it says on 1000")

    def test_whose_rows_and_errors_they_are(self):
        """The scenario's first start is the last release, which has other rows and errors. The table is about this Kiln."""
        self.newer()
        self.scenario(plain("side.by.side", kiln="last").replace('do = "mark"\nname = "here"', 'do = "restart"\nkiln = "this"\nnew = true').replace('count("world.running") == 1', "world(2).revision == 0"))
        now = dict(builds=dict(this=dict(row_off="stand.in_007", errors=["one of ours"])))
        for n, kiln in ((1000, "ours"), (2000, "broken")):  # what is wrong with this Kiln on the new build only
            code, said = self.pipe("run", "--game", str(n), "--once", "--runtime", self.kiln(kiln, **(now if n == 2000 else {})),
                                   "--last", self.kiln("last", world.STAMP.replace("fake", "fake.last"), row_off="stand.in_008", errors=["an old one"]))
            self.assertEqual(code, 0, said)
        got = [json.loads(p.read_text()) for p in sorted(self.runs.glob("lab-*/*/result.json"), key=lambda p: p.stat().st_mtime)]
        self.assertEqual([r["parts"]["game"].split()[0] for r in got], ["1000", "2000"])
        t = runner.games_table([scenarios.Scenario(self.repo / "labs/side.by.side", id="side.by.side")], ["1000", "2000"], got).splitlines()
        self.assertIn("    stand.in_007 is unavailable: switched off", t)
        self.assertIn("one of ours", t[-1])
        self.assertNotIn("stand.in_008", "\n".join(t))
        self.assertNotIn("an old one", "\n".join(t))

    def test_no_answer_on_both_is_not_the_same_answer(self):
        self.newer(die=["start", 7])
        self.scenario(plain(), die=["start", 7])
        code, said = self.pipe("run", "--game", "1000,2000", "--once")
        self.assertEqual(code, 2, said)
        self.assertIn("plain.start on 1000 gives no answer, so there is nothing to compare", said)
        self.assertNotIn("every lab says", said)

    def test_a_build_that_kiln_does_not_know(self):
        """Kiln stays idle on it and loads no mods: that is said after seconds, not after the five minutes a start may take."""
        self.newer(idle="build 07d0 is not verified and policy is verified-only", hostless=True)
        self.scenario(self.smoke(plain()))
        code, said = self.pipe("run", "--set", "smoke", "--game", "old,new", "--once")
        self.assertEqual(code, 2, said)
        self.assertIn("plain.start on 2000: Kiln does nothing on this server, it says: build 07d0 is not verified", said)

    def test_words_that_fit_nothing(self):
        self.scenario(HITS)
        for want, words in (("no scenario has smoke = true", ["--set", "smoke"]), ("only one build of the game", ["--game", "old,new"]),
                            ("names one build twice: 1000, 1000", ["--game", "1000,new"])):
            code, said = self.pipe("run", *words)
            self.assertIn(want, said)
            self.assertIn(code, (3, 4))
        self.scenario(self.smoke(plain(kiln="last")))
        code, said = self.pipe("check", "plain.start")
        self.assertEqual(code, 4)
        self.assertIn("smoke = true: that set runs on any machine", said)

    def test_what_a_branch_touches(self):
        self.scenario(HITS), self.scenario(plain().replace("native/**", "managed/**"))
        world.git(self.repo, "add", "-A")
        world.git(self.repo, "commit", "-qm", "labs")
        world.git(self.repo, "update-ref", "refs/remotes/origin/main", "HEAD")
        self.assertIn("no scenario touches what this branch changes", self.pipe("run", "--set", "touched")[1])
        world.put(self.repo / "native/services/combat/hits.cpp", "// Animal_Test_Dummy, changed\n")
        code, said = self.pipe("run", "--set", "touched")
        self.assertEqual((code, "combat.hits" in said, "plain.start" in said), (0, True, False), said)
        world.git(self.repo, "checkout", "-q", "native")
        world.put(self.repo / "labs/plain.start/steps.py", "# a lab's own folder counts too\n")
        code, said = self.pipe("run", "--set", "touched")
        self.assertEqual((code, "combat.hits" in said, "plain.start" in said), (0, False, True), said)


if __name__ == "__main__":
    unittest.main()
