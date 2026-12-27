# SPDX-License-Identifier: MIT
"""What a helper gets of a run: its shard as the run split it, its part of a build, and a step that measures time."""
import hashlib
import os
import unittest

from tests.made_up_door import SLOW, Several

PART = '''\
#!/usr/bin/env python3
import json, os, sys, time
sys.path.insert(0, "tools/pipe")
import shards
dep = os.environ["PIPE_DEP"]
if os.listdir(dep + "/two") != ["a"]: sys.exit("it takes only a, and sees " + str(os.listdir(dep + "/two")))
units = open(sys.argv[1]).read().split()
mine = shards.pick(units, sys.argv[2], json.load(open(dep + "/.times.json")))
time.sleep(2)
ran = {u: [1, 9.0 if u == "Tiny" else 1.0] for u in mine}
json.dump({"tests": {"run": len(mine), "units": ran, "whole": dict.fromkeys(units, 1)}}, open(os.environ["PIPE_REPORT"], "w"))
'''
SPLIT = '''
[step.two]
run = "run/two.sh"
why = "a build of two parts"
kind = "build"
out = ["a/x", "b/x"]

[step.t]
discover = "t/*.classes"
run = "run/part.py {path} {shard}"
why = "the tests of {name}"
kind = "check"
src = ["tools/pipe/shards.py", "tools/pipe/formats.py"]
deps = ["two:a/*"]
cores = 2
ram_gb = 0.3
split = "class"
shards = 2
'''


class Parts(Several):
    def test_shards_that_take_a_part_of_a_build(self):
        """A helper splits by the times that the run knows, not by its own, and gets only the part that the step takes."""
        self.write("run/two.sh", '#!/bin/sh -e\nmkdir "$PIPE_OUT/a" "$PIPE_OUT/b"\necho A >"$PIPE_OUT/a/x"\necho B >"$PIPE_OUT/b/x"\n')
        self.write("run/part.py", PART, mode=0o755)
        self.write("t/P.classes", "Long\nMid\nTiny\n")
        self.slow(0, SPLIT, '"t"')
        self.ended(self.start("one", "run", "all", "--cores", "2", "--ram-gb", "2"), "one")
        self.assertEqual(["Long", "Tiny"], sorted(self.made()["t/P@1of2"]["tests"]["units"]))
        self.helper("two")
        self.home_run("all", "--ram-gb", "0.5")   # room for one of the two here, whatever they were seen to take
        self.assertEqual({"one", "two"}, {self.where()[f"t/P@{i}of2"] for i in (1, 2)}, self.said("one"))
        self.assertEqual(["Tiny"], [*self.made()["t/P@1of2"]["tests"]["units"]])
        self.assertEqual(3, self.made()["t/P"]["tests"]["run"])
        there = [hashlib.sha256(x).hexdigest() for x in (b"A\n", b"B\n")]
        self.assertEqual([True, False], [os.path.exists(f"{self.home}/two/store/blob/{h[:2]}/{h}") for h in there])

    def test_a_step_that_measures_time_goes_where_it_can_run(self):
        """Home gives that helper nothing else meanwhile."""
        one, two = SLOW.strip("\n").split("\n\n")
        self.slow(2, "\n" + one.replace('["prog"]', '["prog", "slow2"]') + '\nclass = "timing"\nneeds = ["big"]\n\n' + two + "\n")   # slow2 first: until then the helper is there
        self.helper("two", "all", "--has", "big")
        self.home_run()
        self.assertEqual(("two", 1), (self.where()["slow1"], self.ran(1)))


if __name__ == "__main__":
    unittest.main()
