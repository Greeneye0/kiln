# SPDX-License-Identifier: MIT
"""pipe lab check: every mistake of the old labs' first weeks, found without a machine."""
import json
import os
import shutil
import unittest
from unittest import mock

import world
from world import HITS, plain
from lab import cli, judge, scenario as scenarios, verbs


class Check(world.World):
    def wrong(self, text, script=None, mods=None):
        """The mistakes of a scenario, as one text with a line for each."""
        folder = self.scenario(text, script, mods)
        s, found = scenarios.load(folder, self.repo, scenarios.Known(self.repo, [self.repo / "labs"]))
        self.last = found
        return "\n".join(str(p) for p in found if p.level == "wrong")

    def test_a_good_one(self):
        self.assertEqual(self.wrong(HITS), "")
        self.assertEqual(self.wrong(plain()), "")

    def test_one_change_each(self):
        cases = [  # (what stands there, what is written instead, what the message names, the word it proposes)
            ('do = "spawn"', 'do = "spwan"', "spwan", "spawn"),
            ('do  = "swing"', 'do  = "sleep"', "sleep", ""),
            ('who = "A"', 'who = "B"', "'B'", ""),
            ('at  = "dummy"', 'at  = "dumy"', "dumy", "dummy"),
            ('at  = "dummy"\n', "", "at is missing", ""),
            ("times = 3", 'times = "3"', "times", "whole number"),
            ("times = 3", "tims = 3", "tims", "times"),
            ("count = 3, within_s = 5", "count = 3", "within_s", ""),
            ('event = "swing.done"', 'event = "swing.dun"', "swing.dun", "swing.done"),
            ('event = "swing.done"', 'event = "swing.done", line = "x"', "exactly one", ""),
            ('event = "swing.done"', 'event = "swing.done", where = "bott == 1"', "bott", "bot"),
            ('expect = "hits(dummy) == 3"', 'expect = "hits(dummy) = 3"', "==", ""),
            ('expect = "hits(dummy) == 3"', 'expect = "hits(dumy) == 3"', "dumy", "dummy"),
            ('expect = "hits(dummy) == 3"', 'expect = "count(\\"hit.dun\\") == 3"', "hit.dun", "hit.done"),
            ('expect = "hits(dummy) == 3"', 'expect = "__import__(\\"os\\") == 3"', "__import__", ""),
            ('expect = "hits(dummy) == 3"', 'expect = "row(\\"combat.hit\\") == 1"', "combat.hit", "combat.hits"),
            ('expect = "hits(dummy) == 3"', 'expect = "len(lines(\\"other\\", \\"X\\")) == 1"', "other", ""),
            ('kind = "bot"', 'kind = "client"', "not built", ""),
            ('level   = "server"', 'level   = "client"', "not built", ""),
            ('kind = "bot"', 'kind = "bott"', "bott", ""),
            ('rows = ["kiln.labbot"]', 'rows = ["kiln.labot"]', "kiln.labot", "kiln.labbot"),
            ('mods = ["lab-agent"]', 'mods = ["lab-agnt"]', "lab-agnt", "lab-agent"),
            ('mods = ["lab-agent"]', 'mods = ["labbot-test"]', "only the mod lab-agent", ""),
            ('mods = ["lab-agent"]', 'mods = ["labbot-test", "lab-agent"]', "take one of them", ""),
            ("new  = true", 'new  = true\nworld = "old"', "exactly one", ""),
            ("new  = true\n", "", "exactly one", ""),
            ("new  = true", 'new  = true\nconfig = { "../x.json" = "" }', "../x.json", ""),
            ("new  = true", 'new  = true\nconfig = { "kiln/services/x.dll" = "" }', "x.dll", "not a setting"),
            ("new  = true", 'new  = true\nalso = ["Ours/x"]', "Ours/x", "dashes only"),
            ("[[fact]]", '[[step]]\ndo = "restart"\nover = true\n[[fact]]', "over goes with kiln", ""),
            ("[[fact]]", '[[step]]\ndo = "restart"\nnew = true\nback_to = 1\n[[fact]]', "new or back_to", ""),
            ("[[fact]]", '[[step]]\ndo = "restart"\nwithout = ["lab-agnt"]\n[[fact]]', "lab-agnt", "lab-agent"),
            ("[[fact]]", '[[step]]\ndo = "restart"\nwithout = ["files"]\n[[fact]]', "without 'files'", "none of its files"),  # it has no folder files/
            ("[[fact]]", '[[step]]\nwho = "A"\ndo = "command"\nline = "x"\nmod = "keper"\n[[fact]]', "keper", ""),
            ("schema  = 1", "schema  = 2", "schema", ""),
            ("limit_s = 20", "limit_s = 0", "limit_s", ""),
            ("limit_s = 20", "limit = 20", "limit", "limit_s"),
            ('id      = "combat.hits"', 'id      = "combat.hits"\ngate = "yes"', "gate", "true or false"),
            ('native/services/combat/**', 'native/services/combatt/**', "combatt", ""),
            ('id = "three blows were made"', 'id = "three blows hit three times"', "taken", ""),
            ('as = "dummy"', 'as = "A"', "taken", ""),
            ('near = "A"', 'near = "dummy"', "dummy", ""),
            ("by = [2, 0, 0]", "by = [2, 0]", "by", ""),
            ("[[fact]]", "[[facts]]", "facts", "fact"),
            ("times = 3", "times = 0", "times", "from 1"),
            ("within_s = 5", "within_s = 0", "within_s", "more than 0"),
            ("within_s = 5", "within_s = inf", "within_s", "more than 0"),
            ("limit_s = 20", "limit_s = nan", "limit_s", ""),
            ("by = [2, 0, 0]", "by = [2, 0, nan]", "by", ""),
            ("new  = true", 'new  = true\nconfig = { "kiln/config/network.json" = "" }', "network.json", "the lab writes this file itself"),
            ("new  = true", 'new  = true\nconfig = { "./Enshrouded_Server.json" = "" }', "Enshrouded_Server.json", "the lab writes this file itself"),
            ('expect = "hits(dummy) == 3"', 'expect = "hits(dummy) >= 0"', "never below 0", ""),
            ('expect = "hits(dummy) == 3"', 'expect = "0 <= hits(dummy)"', "never below 0", ""),
            ('expect = "hits(dummy) == 3"', 'expect = "hits(dummy) > -1"', "never below 0", ""),
            ('expect = "hits(dummy) == 3"', 'expect = "hits(dummy) == 3 or true"', "always holds", ""),
            ('expect = "hits(dummy) == 3"', 'expect = "len([1, 2]) == 2"', "asks nothing", ""),
            ('expect = "hits(dummy) == 3"', 'expect = "said(\\"x\\", 2) == 0"', "no start 2", "starts 1 times"),
            ('expect = "hits(dummy) == 3"', 'expect = "len(errors(0)) == 0"', "no start 0", ""),
            ('expect = "hits(dummy) == 3"', 'expect = "item_count(dummy, \\"Weapon_T1_1H_Swrod_01\\") == 1"', "Weapon_T1_1H_Swrod_01", "Weapon_T1_1H_Sword_01"),
            ('id = "three blows were made"', 'id = "Kiln caught no fault"', "Kiln caught no fault", "by itself"),
        ]
        for old, new, names, proposes in cases:
            with self.subTest(new):
                self.assertEqual(HITS.count(old), 1, old)
                got = self.wrong(HITS.replace(old, new))
                self.assertIn(names, got)
                self.assertIn(proposes, got)
                self.assertRegex(got, r"(?m)^labs/combat\.hits/scenario\.toml:\d+: ")

    def test_facts_that_can_fail_are_left_alone(self):
        for text in ("hits(dummy) >= 1", "hits(dummy) > 0", "damage(dummy) <= 0", "hits(dummy) - 3 >= 0", "swings(A) >= hits(dummy)", 'said("x", 1) == 0'):
            with self.subTest(text):
                self.assertEqual(self.wrong(HITS.replace("hits(dummy) == 3", text.replace('"', '\\"'))), "")

    def test_a_gate_needs_a_control(self):
        text = HITS.replace("limit_s = 20", "limit_s = 20\ngate = true")
        self.assertEqual(self.wrong(text), "")
        self.assertIn("no [[control]]", self.wrong(text.partition("[[control]]")[0]))

    def test_the_line_is_the_right_one(self):
        got = self.wrong(HITS.replace("times = 3", "tims = 3"))
        line = next(i for i, x in enumerate(HITS.splitlines(), 1) if x.startswith("times"))
        self.assertIn(f"scenario.toml:{line}: ", got)

    def test_all_mistakes_at_once(self):
        got = self.wrong(HITS.replace('"spawn"', '"spwan"').replace("tims", "").replace("times = 3", "tims = 3"))
        self.assertGreaterEqual(len(got.splitlines()), 2)

    def test_no_toml(self):
        self.assertRegex(self.wrong(HITS + "\n[[step\n"), r"scenario\.toml:\d+: is no TOML")

    def test_an_item(self):
        self.assertIn("no item", self.wrong(HITS.replace('do  = "swing"\nat  = "dummy"\ntimes = 3', 'do  = "give"\nitem = "No_Such_Item_At_All"')))

    def test_a_template_is_a_note(self):
        self.assertEqual(self.wrong(HITS.replace("Animal_Test_Dummy", "Animal_Nobody_Wrote")), "")
        self.assertIn("Animal_Nobody_Wrote", "\n".join(map(str, self.last)))

    def test_a_pause_needs_a_reason_and_is_shown(self):
        text = HITS.replace('[[fact]]', '[[step]]\ndo = "pause"\nseconds = 2\n[[fact]]', 1)
        self.assertIn("why is missing", self.wrong(text))
        self.assertEqual(self.wrong(text.replace("seconds = 2", 'seconds = 2\nwhy = "the arrow has no event"')), "")
        self.assertIn("the arrow has no event", "\n".join(map(str, self.last)))

    def script(self, body, step='do = "own"\n'):
        text = HITS.replace("[[fact]]", f"[[step]]\n{step}[[fact]]", 1)
        return self.wrong(text, "import time\n" + body)

    def test_steps_py(self):
        self.assertEqual(self.script('def own(lab):\n    lab.pause(1, "why")\n'), "")
        for body, names in (("def own(lab):\n    time.sleep(3)\n", "sleep"), ("def own(lab):\n    lab.slep(3)\n", "slep"), ("def own(lab):\n    return eval('1')\n", "eval"),
                            ("def own(lab):\n    return undefined_name\n", "undefined_name"), ("def own(lab)\n", "no Python"), ("def own(x):\n    pass\n", "own"),
                            ("def own(lab):\n    lab.pause(1)\n", "why"), ("import subprocess\ndef own(lab):\n    pass\n", "subprocess"),
                            ("def own(lab, more):\n    pass\n", "needs more"), ("def swing(lab):\n    pass\ndef own(lab):\n    pass\n", "already"),
                            ("def own(lab):\n    pass\ndef hits(record):\n    pass\n", "already"),
                            ("from time import sleep as nap\ndef own(lab):\n    nap(3)\n", "no sleep"), ("import asyncio\ndef own(lab):\n    pass\n", "asyncio"),
                            ("import os\ndef own(lab):\n    os.system('ls')\n", "os.system"), ("def own(lab):\n    lab.do('swng', 'A', at='dummy')\n", "'swing'"),
                            ("def own(lab):\n    lab.do('swing', 'A', at='dummy', tims=3)\n", "'times'"), ("def own(lab):\n    lab.do('swing', 'A')\n", "at is missing"),
                            ("def own(lab):\n    lab.do('swing', at='dummy')\n", "who does it"), ("def own(lab):\n    lab.wait('swing.dun', within_s=1)\n", "swing.done"),
                            ("def own(lab):\n    lab.came(event='hit.dun')\n", "hit.done"), ("def own(lab):\n    lab.bots['A'].bot.mov_to(1)\n", "move_to"),
                            ("def own(lab):\n    lab.labbot.spwn_fixture('x')\n", "spawn_fixture"), ("def own(lab):\n    lab.player('A').bot.stay(2)\n", "no sleep"),
                            ("def own(lab):\n    end = time.monotonic() + 5\n    while time.monotonic() < end:\n        pass\n", "this loop never asks"),
                            ("def own(lab):\n    return 'Weapon_T1_1H_Swrod_01'\n", "Weapon_T1_1H_Sword_01")):
            with self.subTest(body):
                self.assertIn(names, self.script(body))

    def test_what_steps_py_may_do(self):
        good = """def own(lab, what):
    lab.do("swing", "A", at="dummy", times=2)
    lab.wait("swing.done", count=2, within_s=5)
    while lab.came("hit.done", within_s=1) < 1:
        lab.settle(10)
    lab.player("A").bot.move_to(1, 2, 3)
    lab.labbot.spawn_fixture("X", 1, 2, 3)
    lab.pause(1, "no event tells it")
    return "SOME_WORD"
"""
        self.assertEqual(self.script(good, 'do = "own"\nwhat = { a = ["Weapon_T1_1H_Sword_01"] }\n'), "")
        self.assertIn("waits without an event", "\n".join(map(str, self.last)))  # a pause is shown to everybody
        self.assertIn("Weapon_T1_1H_Swrod_01", self.script(good, 'do = "own"\nwhat = { a = ["Weapon_T1_1H_Swrod_01"] }\n'))

    def test_a_mod_that_cannot_be_used(self):
        text = HITS.replace('mods = ["lab-agent"]', 'mods = ["lab-agent", "probe"]')
        self.assertIn("probe", self.wrong(text))
        self.assertEqual(self.wrong(text, mods={"probe": ""}), "")
        world.put(self.repo / "labs/combat.hits/mods/probe/kiln.mod.json", '{"id": "other"}')
        self.assertIn("other", self.wrong(text))
        world.put(self.repo / "labs/combat.hits/mods/probe/kiln.mod.json", '{"id": "probe", "dependencies": {"missing-one": "*"}}')
        self.assertIn("missing-one", self.wrong(text))

    def test_the_command(self):
        self.scenario(HITS)
        self.scenario(plain())
        code, said = self.pipe("check")
        self.assertEqual((code, "PASS: 2 scenarios" in said), (0, True), said)
        self.scenario(HITS.replace("times = 3", "tims = 3"))
        code, said = self.pipe("check", "--json")
        self.assertEqual(code, 4)
        self.assertIn("tims", json.loads(said)["problems"][0]["text"])
        self.assertEqual(self.pipe("check", "plain.start")[0], 0)
        for args in (["check", "plain.strat"], ["check", "--jsn"], ["chek"], ["run", "--gat"], []):
            code, said = self.pipe(*args)
            self.assertEqual(code, 4, args)
        self.assertIn("plain.start", self.pipe("check", "plain.strat")[1])

    def test_as_a_step_of_the_engine(self):
        """A step sees its declared files in a folder that is no checkout: the same mistakes are found, and a file has the same name for the keys."""
        self.scenario(HITS.replace("Animal_Test_Dummy", "Animal_Tset_Dummy").replace("kiln.labbot", "kiln.labbto").replace("native/services", "native/servcies"))
        code, said = self.pipe("check")
        self.assertEqual((code, said.count("scenario.toml")), (4, 3), said)
        step = self.tmp / "step"
        shutil.copytree(self.repo, step, ignore=shutil.ignore_patterns(".git"))
        os.chdir(step)
        with mock.patch.dict(os.environ, PIPE_SRC=str(step)):
            self.assertEqual(self.pipe("check"), (code, said))
        os.chdir(self.repo)
        (self.tmp / "scratch").mkdir()
        self.assertEqual(cli.tree_of(step, "").files, cli.tree_of(self.repo, str(self.tmp / "scratch")).files)

    def test_private_scenarios_stay_outside(self):
        self.scenario(plain())
        outside = self.tmp / "private"
        outside.mkdir()
        (self.repo / "labs/plain.start").rename(outside / "plain.start")
        self.scenario(plain("plain.other"))
        self.assertIn("PASS: 1 ", self.pipe("check")[1])
        self.assertIn("PASS: 2 ", self.pipe("check", "--labs", outside)[1])


class Real(unittest.TestCase):
    def test_the_readme_has_every_word(self):
        text = (world.REPO / "labs/README.md").read_text(encoding="utf-8")
        missing = [n for n in [*verbs.VERBS, *judge.FUNCTIONS] if f"| `{n}" not in text]
        self.assertEqual(missing, [])


if __name__ == "__main__":
    unittest.main()
