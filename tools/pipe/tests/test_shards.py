# SPDX-License-Identifier: MIT
"""split = "class": every unit in exactly one shard, by the last known times, and a sum that notices what is missing."""
import json
import os
import subprocess
import sys
import textwrap
import unittest

from tests.made_up import PIPE, SmallBuild, events
import shards
from formats import PipeError
from tests.test_graph import OK, load

ENTRY = '''
    [check.tests]
    discover = "t/**/*.csproj"
    run = "run/a.sh {name} {shard}"
    why = "test {name}"
    split = "class"
    shards = 2
    '''


class Pick(unittest.TestCase):
    def test_every_unit_once_and_the_long_ones_apart(self):
        times = {"a": 10.0, "b": 6.0, "c": 5.0, "gone": 99.0}
        self.assertEqual([["a", "d", "e"], ["b", "c"]], [shards.pick("edcba", f"{i}of2", {**times, "d": 0.5, "e": 1.0}) for i in (1, 2)])
        units = [f"U{i}" for i in range(100)]
        for known in ({}, {u: i / 7 for i, u in enumerate(units[:60])}):
            for n in (2, 3, 7, 150):
                parts = [shards.pick(units, f"{i}of{n}", known) for i in range(1, n + 1)]
                self.assertEqual(sorted(units), sorted(sum(parts, [])))
        self.assertEqual([25] * 4, [len(shards.pick(units, f"{i}of4", {})) for i in (1, 2, 3, 4)])

    def test_a_unit_nobody_measured_counts_like_the_middle_one(self):
        times = {"a": 1.0, "b": 4.0, "c": 50.0}
        self.assertEqual([["c"], ["a", "b", "new"]], [shards.pick([*times, "new"], f"{i}of2", times) for i in (1, 2)])

    def test_as_a_program(self):
        r = subprocess.run([sys.executable, f"{PIPE}/shards.py", "2of2", "/dev/stdin"], input="{}", capture_output=True, text=True, timeout=20)
        self.assertEqual((0, ""), (r.returncode, r.stdout))
        for shard in ("3of2", "0of2", "all"):
            with self.assertRaisesRegex(PipeError, "is no shard: it looks like 2of4"):
                shards.pick(["a"], shard, {})


class AddUp(unittest.TestCase):
    WHOLE = {"A": 3, "B": 2}

    def faults(self, *units, whole=None):
        results = [{"step": f"t@{i}of2", "tests": {"run": 5, "skipped": 1, "why": {"x": 1}, "units": u, "whole": whole or self.WHOLE}}
                   for i, u in enumerate(units, 1)]
        return shards.add_up(results)

    def test_all_there(self):
        faults, tests = self.faults({"A": [3, 1.5]}, {"B": [2, 0.5]})
        self.assertEqual(([], {"run": 10, "skipped": 2, "why": {"x": 2}, "units": {"A": [3, 1.5], "B": [2, 0.5]}}), (faults, tests))
        self.assertEqual({"A": 1.5, "B": 0.5}, shards.units_of({"tests": tests}))

    def test_what_is_wrong(self):
        for units, needle in (([{"A": [3, 1]}, {}], "B is in no shard: its 2 test cases did not run"),
                              ([{"A": [3, 1], "B": [2, 1]}, {"B": [2, 1]}], "B ran in two shards: t@1of2 and t@2of2"),
                              ([{"A": [1, 1]}, {"B": [2, 1]}], "A has 3 test cases, t@1of2 ran 1"),
                              ([{"A": [3, 1], "C": [1, 1]}, {"B": [2, 1]}], "C ran in t@1of2, but no shard names it")):
            with self.subTest(needle):
                self.assertEqual(1, len(self.faults(*units)[0]))
                self.assertIn(needle, self.faults(*units)[0][0])
        one = {"step": "t@1of2", "tests": {"run": 1, "units": {"A": [3, 1], "B": [2, 1]}, "whole": self.WHOLE}}
        two = {"step": "t@2of2", "tests": {"run": 1, "units": {}, "whole": {"A": 3, "B": 2, "C": 7}}}
        self.assertEqual(["C: t@1of2 sees 0 test cases in it, t@2of2 sees 7"], shards.add_up([one, two])[0])
        self.assertIn("t@2of2 did not report its units", shards.add_up([one, {"step": "t@2of2", "tests": None}])[0][0])
        self.assertEqual(["no shard found any test"], shards.add_up([{**one, "tests": {"units": {}, "whole": {}}}])[0])


class InTheGraph(unittest.TestCase):
    def test_the_shards_and_their_sum(self):
        g = load(OK, checks=ENTRY + 'deps = ["a:bin/{name}/*"]\nneeds = ["dotnet"]')
        self.assertEqual(["tests/A.Tests@1of2", "tests/A.Tests@2of2", "tests/A.Tests", "tests/B.Tests@1of2", "tests/B.Tests@2of2", "tests/B.Tests"],
                         g.entries["tests"])
        s, whole = g.steps["tests/A.Tests@2of2"], g.steps["tests/A.Tests"]
        self.assertEqual((("run/a.sh", "A.Tests", "2of2"), "2of2", ("a",), (("a", ("bin/A.Tests/*",)),)), (s.run, s.shard, s.deps, s.takes))
        self.assertEqual(("sum", ("tests/A.Tests@1of2", "tests/A.Tests@2of2"), (), ()), (whole.shard, whole.deps, whole.takes, whole.needs))
        self.assertEqual(["a", "tests/A.Tests@1of2", "tests/A.Tests@2of2", "tests/A.Tests"], [x.name for x in g.wanted("tests/A.Tests")])

    def test_what_cannot_be_split(self):
        for change, needle in ((("shards = 2", "shards = 1"), "needs shards, a whole number above 1"), (("shards = 2", ""), "needs shards, a whole"),
                               (('split = "class"', ""), "shards goes with split = class or file or spec"), (("{shard}", "x"), "needs {shard} in run"),
                               (("shards = 2", 'shards = 2\nout = ["*"]'), "is for checks without outputs"),
                               (("shards = 2", 'shards = 2\nkind = "build"'), "is for checks without outputs")):
            with self.subTest(change), self.assertRaises(PipeError) as e:
                load(OK, checks=ENTRY.replace(*change))
            self.assertIn(needle, str(e.exception))


class InARun(SmallBuild):
    """A made-up test project: a list of classes with their number of cases; the script runs those of its shard."""
    SCRIPT = '''\
        #!/usr/bin/env python3
        import json, os, sys, time
        sys.path.insert(0, "tools/pipe")
        import shards
        whole = dict(line.split() for line in open(sys.argv[1]))
        whole = {k: int(v) for k, v in whole.items()}
        times = json.load(open(os.environ["PIPE_DEP"] + "/.times.json"))
        mine = shards.pick(whole, sys.argv[2], times)
        print("runs", *mine, "by", json.dumps(times, sort_keys=True))
        units = {u: [whole[u], float(whole[u])] for u in mine if u != "Forgotten"}
        json.dump({"tests": {"run": sum(c for c, _ in units.values()), "units": units, "whole": whole}}, open(os.environ["PIPE_REPORT"], "w"))
        sys.exit("Red" in mine)
        '''

    def setUp(self):
        super().setUp()
        for n in ("shards.py", "formats.py"):
            with open(f"{PIPE}/{n}", encoding="utf-8") as f:
                self.write(f"tools/pipe/{n}", f.read())
        self.write("run/part.py", textwrap.dedent(self.SCRIPT), mode=0o755)
        self.classes("Long 60", "Mid 30", "Small 20", "Tiny 10")
        self.steps('''
            [step.t]
            discover = "t/*.classes"
            run = "run/part.py {path} {shard}"
            why = "the tests of {name}"
            kind = "check"
            src = ["tools/pipe/shards.py", "tools/pipe/formats.py"]
            split = "class"
            shards = 2
            ''')
        self.commit()

    def classes(self, *lines):
        self.write("t/P.classes", "\n".join(lines) + "\n")

    def test_split_again_by_the_times_of_the_last_run(self):
        r = self.pipe("run", "t", want=0)
        self.assertIn("runs Long Small by {}", self.pipe("log", "t/P@1of2").stdout)
        self.assertEqual((120, {"Long": [60, 60.0], "Mid": [30, 30.0], "Small": [20, 20.0], "Tiny": [10, 10.0]}),
                         (self.result("t/P")["tests"]["run"], self.result("t/P")["tests"]["units"]))
        self.assertIn("GREEN  3 of 3", r.stdout)
        self.assertIn("PASS  the tests of P\n", r.stdout + "\n")
        self.pipe("run", "t", want=0)
        self.assertIn('runs Long by {"Long": 60.0,', self.pipe("log", "t/P@1of2").stdout)
        self.assertIn("runs Mid Small Tiny by", self.pipe("log", "t/P@2of2").stdout)
        self.assertIn("the times it was split by: changed", self.pipe("why", "t/P@1of2", self.newest_run(), want=0).stdout)
        self.assertIn("(it was never started)", self.pipe("log", "t/P").stdout)

    def test_a_class_that_no_shard_ran(self):
        self.classes("Long 60", "Forgotten 7", "Tiny 1")
        r = self.pipe("run", "t", want=4)
        self.assertIn("BROKEN  t/P  Forgotten is in no shard: its 7 test cases did not run", r.stdout)
        self.assertEqual(["PASS", "PASS", "BROKEN"], [self.result(s)["verdict"] for s in ("t/P@1of2", "t/P@2of2", "t/P")])
        self.classes("Long 60", "Tiny 1")
        self.pipe("run", "t", want=0)

    def test_a_red_shard(self):
        self.classes("Red 1", "Good 1")
        r = self.pipe("run", "t", want=1)
        self.assertEqual(["FAIL", "PASS"], [self.result(s)["verdict"] for s in ("t/P@2of2", "t/P@1of2")])
        self.assertEqual([["t/P@2of2"]], [e["because"] for e in events(self) if e["ev"] == "skip"])
        self.assertIn("RED  1 of 3", r.stdout)

    def test_one_shard_alone(self):
        self.pipe("run", "t/P@2of2", want=0)
        self.assertEqual({"t/P@2of2"}, {e["step"] for e in events(self) if e["ev"] == "end"})
        self.assertFalse(os.path.exists(f"{self.store}/rec/t/P"))
        self.assertRegex(self.pipe("plan", "t", want=0).stdout, r"3 to run, 0 from the store")


if __name__ == "__main__":
    unittest.main()
