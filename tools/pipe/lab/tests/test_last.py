# SPDX-License-Identifier: MIT
"""Is Kiln broken, or the lab? A red is played again on the last released Kiln, on the same machine. The faults here are made on purpose."""
import json
from pathlib import Path
import signal
import unittest

import world
from world import HITS, SHORT, STAMP, plain
from lab import judge, parts

LAST = "Kiln 0.1.0-fake+20251201.7654321"
TWO = SHORT + '''
[[fact]]
id = "the blows hurt"
expect = "damage(dummy) > 0"
'''


class Last(world.Running):
    def judge(self, text, now=None, last=None, *args, **kw):
        """The result of a scenario with a Kiln that has the faults `now`, and a last release that has the faults `last`."""
        self.scenario(text, **kw)
        return self.run_lab("--once", "--runtime", self.kiln("now", **now or {}), "--last", self.kiln("last", LAST, **last or {}), *args)

    def starts(self):
        """How many servers were started, by the Kiln they had."""
        out = []
        for f in sorted(self.runs.glob("lab-*/*/try-*/evidence/**/record.json")):
            out += [f"{f.parent.name}:{x['kiln']}" for x in json.loads(f.read_text())["health"].get("starts", [])]
        return sorted(out)

    # ---- the four faults of the plan ----
    def test_a_kiln_that_crashes_in_its_start(self):
        r, said = self.judge(HITS, dict(die=["start", 1]))
        self.assertEqual(r["verdict"], "FAIL", said)
        self.assertRegex(r["message"], r"ended by itself \(code 1\) while it came up.*The last release \(0.1.0-fake\+20251201.7654321\) lasts here")
        self.assertEqual(self.starts(), ["evidence:this", "last:this"])
        self.assertIn("Kiln is broken here", said)

    def test_a_port_that_is_taken(self):
        r, said = self.judge(HITS, dict(port_taken=True))
        self.assertEqual(r["verdict"], "INFRA", said)
        self.assertIn("could not open the lab port", r["message"])
        self.assertEqual(self.starts(), ["evidence:this"])  # the machine's own fault: nobody asks the last release

    def test_a_typo_starts_nothing(self):
        self.scenario(HITS.replace('do  = "swing"', 'do  = "swnig"'))
        code, said = self.pipe("run", "--runtime", self.kiln("now"), "--last", self.kiln("last", LAST))
        self.assertEqual(code, 4, said)
        self.assertIn("there is no verb 'swnig'; did you mean 'swing'?", said)
        self.assertIn("no server was started", said)
        self.assertEqual(list(self.runs.glob("lab-*")), [])

    def test_a_machine_that_ends_in_the_run(self):
        """The runner and its server are gone in the middle, as when the machine is taken away. Another machine finishes it, with the same answer
        as if nothing had been, and what is left on this one is cleared by the next run."""
        self.scenario(HITS.replace("times = 3", "times = 3").replace("within_s = 5", "within_s = 9"), rate=60, hang="swing")
        p, log = self.process("run", "--runtime", str(self.kiln("now")))
        self.until(lambda: "combat" in str(list(self.runs.glob("lab-*/*/try-1/lab/server/kiln/logs/kiln.log"))) and "bot.spawned" in self.record_of_events(), "the player")
        p.send_signal(signal.SIGKILL)
        p.wait()
        self.assertEqual(list(self.runs.glob("lab-*/*/result.json")), [])  # no verdict at all, so nobody can take it for one
        self.until(lambda: self.left_behind() == [], "the server's end")
        self.scenario(HITS)
        code, said = self.pipe("run", "--runtime", self.kiln("now"))
        self.assertEqual(code, 0, said)
        self.assertEqual(list(self.runs.glob("lab-*/*/try-*/lab*")), [])

    # ---- facts that do not hold ----
    def test_a_kiln_that_loses_hits(self):
        r, said = self.judge(SHORT, dict(lose=1))
        self.assertEqual(r["verdict"], "FAIL", said)
        self.assertIn("With the last release (0.1.0-fake+20251201.7654321) this holds here: three blows hit three times", r["message"])
        self.assertEqual(self.starts(), ["evidence:this", "last:this"])
        self.assertEqual(sorted(k for k in r["parts"] if "runtime" in k), ["last/runtime", "runtime"])
        self.assertNotEqual(r["parts"]["runtime"], r["parts"]["last/runtime"])

    def test_the_last_release_loses_them_too(self):
        r, said = self.judge(SHORT, dict(lose=1), dict(lose=2))
        self.assertEqual(r["verdict"], "INFRA", said)
        self.assertIn("the same does not hold here. So it is not new in this Kiln, or it is this machine: another one has to say", r["message"])

    def test_an_old_fault_does_not_hide_a_new_one(self):
        """Both are red. The last release lost one blow, this one loses all: the second fact is new."""
        r, said = self.judge(TWO, dict(lose=3), dict(lose=1))
        self.assertEqual(r["verdict"], "FAIL", said)
        self.assertRegex(r["message"], r"With the last release \(.*\) this holds here: the blows hurt$")

    def test_a_green_asks_nobody(self):
        r, said = self.judge(HITS, None, dict(die=["start", 1]))
        self.assertEqual(r["verdict"], "PASS", said)
        self.assertEqual(self.starts(), ["evidence:this"])

    def test_a_last_release_that_gives_no_answer_excuses_nothing(self):
        for last, words in ((dict(never=True), "gave no answer: a control does not hold there: three blows were made"), (dict(row_off="kiln.labbot"), "gave no answer"),
                            (dict(port_taken=True), "gave no answer: the server could not open the lab port"), (dict(drops="hit.done"), "gave no answer")):
            with self.subTest(last):
                r, said = self.judge(SHORT, dict(lose=1), last)
                self.assertEqual(r["verdict"], "FAIL", said)
                self.assertIn(words, r["message"])
                parts._remove(self.runs)

    def test_a_last_release_that_stopped_halfway_excuses_nothing(self):
        """No hit there either, but because nobody struck: it did not get to the end of the scenario."""
        waits = SHORT.replace("[[fact]]", '[[step]]\ndo = "wait"\nevent = "hit.done"\nwithin_s = 0.6\n[[fact]]', 1)
        r, said = self.judge(waits, dict(lose=1), dict(never=True))
        self.assertEqual(r["verdict"], "FAIL", said)
        self.assertRegex(r["message"], r"The last release \(.*\) gave no answer: step 3 \(wait\): ")

    def test_it_dies_only_in_the_last_release(self):
        r, said = self.judge(SHORT, dict(lose=1), dict(die=["swing", 5]))
        self.assertEqual(r["verdict"], "INFRA", said)
        self.assertIn("does not even last here", r["message"])

    # ---- a server that is gone ----
    def test_a_crash_that_the_last_release_has_too(self):
        r, said = self.judge(HITS, dict(die=["swing", 139]), dict(die=["swing", 139]))
        self.assertEqual(r["verdict"], "INFRA", said)
        self.assertRegex(r["message"], r"code 139.*The last release \(.*\) does not last here either: .*The game without Kiln starts here")
        self.assertEqual(self.starts(), ["bare:none", "evidence:this", "last:this"])

    def test_a_game_that_does_not_start_at_all(self):
        broken = self.tmp / "made/game"
        world.put(broken / "fake-game.json", json.dumps(dict(die=["start", 7])))
        parts.Parts(self.store).add("game", "1001", broken, dict(exe_sha256="0" * 64))
        r, said = self.judge(HITS, None, None, "--game", "1001")
        self.assertEqual(r["verdict"], "INFRA", said)
        self.assertIn("Not even the game without Kiln starts here", r["message"])

    def test_a_crash_and_a_last_release_that_cannot_say(self):
        r, said = self.judge(HITS, dict(die=["swing", 139]), dict(port_taken=True))
        self.assertEqual(r["verdict"], "UNSURE", said)
        self.assertIn("gave no answer: the server could not open the lab port", r["message"])

    def test_killed_from_outside_is_nobodys_fault(self):
        r, said = self.judge(HITS, dict(killed="swing"))
        self.assertEqual(r["verdict"], "INFRA", said)
        self.assertEqual(self.starts(), ["evidence:this"])

    # ---- how ----
    def test_the_second_try_asks_again(self):
        self.scenario(SHORT)
        r, said = self.run_lab("--runtime", self.kiln("now", lose=1), "--last", self.kiln("last", LAST))
        self.assertEqual(r["verdict"], "FAIL", said)
        self.assertEqual(self.starts(), ["evidence:this", "evidence:this", "last:this", "last:this"])

    def test_the_evidence_can_be_judged_again(self):
        r, said = self.judge(SHORT, dict(lose=1), dict(lose=2))
        code, again = self.pipe("judge", r["evidence"])
        self.assertEqual(code, 3, again)
        self.assertIn("the same does not hold here", again)
        looser = self.tmp / "looser/combat.hits"
        world.put(looser / "scenario.toml", (self.repo / "labs/combat.hits/scenario.toml").read_text().replace("hits(dummy) == 3", "hits(dummy) == 1"))
        code, again = self.pipe("judge", r["evidence"], "--with", looser)  # 1 hit in the last release, 2 in this one
        self.assertEqual(code, 1, again)
        self.assertIn("this holds here: three blows hit three times", again)

    def test_a_stop_while_the_last_release_plays(self):
        folder = self.scenario(SHORT)
        setup, known, found = self.setup_of(folder)
        for option, kiln in (("", self.kiln("now", lose=1)), ("last/", self.kiln("last", LAST))):
            setup.choose("runtime", setup.parts.add("runtime", option.strip("/") or "now", kiln).key, option=option)
        setup.say = lambda text: "the last release plays it" in text and setup.stop.set()
        _, (r,) = world.runner.run_all(found, setup, known)
        self.assertEqual(r["verdict"], "STOPPED")

    def test_it_must_be_a_kiln_with_its_own_tools(self):
        self.scenario(HITS)
        now, last = self.kiln("now", lose=1), self.kiln("last", LAST)
        (last / "kiln/services/kiln-labbot.dll").unlink()
        code, said = self.pipe("run", "--once", "--runtime", now, "--last", last)
        self.assertEqual(code, 1, said)
        self.assertIn("name it with --last-tools", said)
        self.assertIn("gave no answer", said)
        world.put(self.tmp / "tools/kiln/services/kiln-labbot.dll", f"MZ\0{LAST.removeprefix('Kiln ')}\0")
        code, said = self.pipe("run", "--once", "--runtime", now, "--last", last, "--last-tools", self.tmp / "tools")
        self.assertEqual(code, 1, said)
        self.assertIn("this holds here", said)
        self.assertEqual(self.pipe("run", "--last-tools", self.tmp / "tools")[0], 4)


class Starts(world.Running):
    """Starts of one server with the last release and with this one."""
    TEXT = '''
schema = 1
id      = "kiln.update"
about = "A world of the last release"
level = "server"
touches = ["native/**"]
limit_s = 30
[server]
new = true
kiln = "last"
mods = ["lab-agent"]
[[player]]
name = "A"
kind = "bot"
[[step]]
do = "restart"
kiln = "this"
config = { "kiln/config/own.json" = { mine = 1 } }
[[step]]
do = "restart"
kiln = "last"
[[step]]
do = "restart"
[[fact]]
id = "each start had its Kiln"
expect = 'said("OLD", 1) == 1 and said("NEW", 2) == 1 and said("OLD", 3) == 1 and said("OLD", 4) == 1'
[[control]]
id = "the player was there each time"
expect = 'count("bot.spawned") == 4'
'''.replace('"OLD"', f'"{LAST} starting"').replace('"NEW"', f'"{STAMP} starting"')

    def run_it(self, text=None, **last):
        self.scenario(text or self.TEXT)
        now, old = self.kiln("now"), self.kiln("last", LAST, **last)
        world.put(old / "kiln/services/kiln-gone.dll", "only the last release has it")
        world.put(now / "kiln/services/kiln-new.dll", "only this one has it")
        for k in (now, old):
            world.put(k / "kiln/config/own.json", "{}")
        return self.run_lab("--once", "--runtime", now, "--last", old, "--keep-lab")

    def tearDown(self):
        for p in self.runs.glob("lab-*/*/try-*/lab*"):
            parts._remove(p)
        super().tearDown()

    def test_an_update_and_back(self):
        r, said = self.run_it()
        self.assertEqual(r["verdict"], "PASS", said)
        self.assertEqual([x["kiln"] for x in r["health"]["starts"]], ["last", "this", "last", "last"])
        self.assertEqual({k for k in r["parts"] if "runtime" in k}, {"runtime", "last/runtime"})
        server = next(self.runs.glob("lab-*/*/try-1/lab/server"))
        self.assertTrue((server / "kiln/services/kiln-gone.dll").is_file())
        self.assertFalse((server / "kiln/services/kiln-new.dll").exists())
        self.assertEqual(json.loads((server / "kiln/config/own.json").read_text()), dict(mine=1))  # an update leaves the settings alone
        self.assertEqual(json.loads((server / "kiln/kiln.json").read_text())["server"]["policy"], "any")

    def test_the_reference_has_the_last_release_in_every_start(self):
        text = self.TEXT.replace('said("' + LAST + ' starting", 4) == 1', "world(4).revision == 99")
        r, said = self.run_it(text)
        self.assertEqual(r["verdict"], "INFRA", said)
        last = json.loads(next(self.runs.glob("lab-*/*/try-1/evidence/last/record.json")).read_text())
        self.assertEqual({x["stamp"] for x in last["health"]["starts"]}, {LAST})

    def test_nobody_named_the_last_release(self):
        self.scenario(self.TEXT)
        code, said = self.pipe("run", "--runtime", self.kiln("now"))
        self.assertEqual(code, 3, said)
        self.assertIn("nobody named it: --last FOLDER", said)
        self.scenario(self.TEXT.replace('kiln = "this"', 'kiln = "next"'))
        code, said = self.pipe("check")
        self.assertEqual(code, 4)
        self.assertIn('kiln: must be "this" or "last"', said)


class Order(unittest.TestCase):
    """judge.blame_… alone: every way it can go."""

    def last(self, end="done", ok=True, control=True, bare=None):
        return dict(name="1.0", end=end, why="it ended", bare=bare, bare_why="", facts=[dict(id="f", ok=ok, found="x")], controls=[dict(id="c", ok=control, found="y")])

    def test_facts(self):
        def said(last):
            return judge.decide("done", "", [dict(id="f", ok=False, found="0")], [dict(id="c", ok=True, found="")], last=last)[0]
        self.assertEqual(said(None), "FAIL")
        for how, want in ((dict(), "FAIL"), (dict(ok=False), "INFRA"), (dict(ok=None), "FAIL"), (dict(ok=False, control=False), "FAIL"), (dict(ok=False, end="early"), "FAIL"),
                          (dict(end="gone"), "INFRA"), (dict(ok=False, end="machine"), "FAIL"), (dict(ok=False, end="broken"), "FAIL")):
            with self.subTest(how):
                self.assertEqual(said(self.last(**how)), want)

    def test_a_server_that_is_gone(self):
        def said(last):
            return judge.decide("gone", "it ended", [], [], last=last)[0]
        self.assertEqual(said(None), "UNSURE")
        for how, want in ((dict(), "FAIL"), (dict(ok=False), "FAIL"), (dict(end="early"), "FAIL"), (dict(end="gone"), "INFRA"), (dict(end="gone", bare=False), "INFRA"),
                          (dict(end="gone", bare=True), "INFRA"), (dict(end="machine"), "UNSURE"), (dict(end="broken"), "UNSURE")):
            with self.subTest(how):
                self.assertEqual(said(self.last(**how)), want)

    def test_what_is_no_red_is_not_asked(self):
        for end, verdict in (("done", "PASS"), ("done", "UNSURE"), ("early", "UNSURE"), ("machine", "INFRA"), ("broken", "BROKEN"), ("stopped", "STOPPED")):
            self.assertFalse(judge.asks_last(verdict, end))
        self.assertTrue(judge.asks_last("FAIL", "done") and judge.asks_last("UNSURE", "gone"))


if __name__ == "__main__":
    unittest.main()
