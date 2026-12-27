# SPDX-License-Identifier: MIT
"""Hold the cores and memory steps have used, with enough room for any one of them to grow."""
import dataclasses
import json
import unittest

from tests.made_up import SmallBuild, events
from tests.made_up_door import SeveralMachines

import execute
import graph as graphs

STEP = graphs.Step("s", "s", "steps.toml", "check", ("run/s.sh",), "s", cores=16, ram_gb=6, cls="pure")

# Takes so many MB and keeps them for a second.
EAT = "python3 -c 'import os, time; x = [bytearray(1 << 20) for _ in range(int(os.environ.get(\"MB\", \"1\")))]; time.sleep(1)'\n"


class Share(unittest.TestCase):
    def test_nothing_is_known(self):
        self.assertEqual((10, 10, 6), execute.share(STEP, 6, None, 10, 12))
        self.assertEqual((5, 5, 6), execute.share(STEP, 6, None, 10, 5.5), "half of what it can use is enough")
        self.assertIsNone(execute.share(STEP, 6, None, 10, 4))

    def test_what_was_seen(self):
        self.assertEqual((14, 2.5, 900 / 1024), execute.share(STEP, 6, (600, 2.3), 14, 17), "up to the next half core and 1.5 times peak memory")
        self.assertEqual((14, 2.5, 6), execute.share(STEP, 6, (6000, 2.5), 14, 17), "never more than it names")
        self.assertEqual((14, 0.5, 0.5), execute.share(STEP, 6, (20, 0.01), 14, 0.5), "nor less than the least")
        self.assertEqual((14, 14, 0.5), execute.share(STEP, 6, (20, 90), 14, 17))
        self.assertIsNone(execute.share(STEP, 6, (600, 2.3), 14, 2))

    def test_simultaneous_growth_on_a_helper(self):
        import far
        import types
        helper = far.Helper("other", dict(id="1", cores=16, ram_gb=27, offers=[], kinds=["check"]))
        task = types.SimpleNamespace(step=STEP, next=("declared", 1.0))
        seen = (20, 0.1)
        for i in range(5):
            _, held, gb = helper.room(task, seen)
            helper.tasks[i] = task, held, gb, 0
        # 5 x 0.5 held and any one of the five may grow to 6. A new job that holds all of 19 fits exactly.
        big = types.SimpleNamespace(step=dataclasses.replace(STEP, ram_gb=19), next=("declared", 1.0))
        self.assertIsNotNone(helper.room(big, None))
        big.step = dataclasses.replace(STEP, ram_gb=19.01)
        self.assertIsNone(helper.room(big, None))
        big.step = dataclasses.replace(STEP, ram_gb=25)
        self.assertIsNone(helper.room(big, seen), "also count the newcomer if it would grow most")
        self.assertIsNotNone(helper.room(big, seen, empty=True))

    def test_time_is_measured_alone(self):
        timing = dataclasses.replace(STEP, cls="timing")
        self.assertEqual((10, 10, 6), execute.share(timing, 6, (20, 1), 10, 12))
        for kind in ("lab", "effect"):
            self.assertEqual((10, 10, 6), execute.share(dataclasses.replace(STEP, kind=kind), 6, (20, 1), 10, 12))


class Sizes(SmallBuild):
    def two(self, fields="ram_gb = 1.5\n", script=EAT):
        """Two checks of the same kind. As a step themselves these tests have little memory (2.5 GB), so nothing here is bigger."""
        self.write("run/eat.sh", "#!/bin/bash\n" + script)
        self.steps("".join(f'[step.{n}]\nrun = "run/eat.sh"\nwhy = "{n}"\nkind = "check"\nsrc = ["run/eat.sh"]\nenv = ["MB"]\n{fields}' for n in ("a", "b")) +
                   '[target.two]\nwhy = "two"\nsteps = ["a", "b"]\n')

    def order(self):
        return [e["ev"] for e in events(self) if e["ev"] in ("start", "end")]

    def starts(self, step=None):
        return [e for e in events(self) if e["ev"] == "start" and step in (None, e["step"])]

    def test_previous_small_steps_still_need_room_to_grow(self):
        self.two()
        self.pipe("run", "two", want=0, PIPE_RAM_GB="2")
        self.assertEqual(["start", "end", "start", "end"], self.order(), "nothing is known yet: each gets its 1.5 GB")
        self.assertEqual(1.5, self.starts()[0]["held"][1])
        self.pipe("run", "two", want=0, PIPE_RAM_GB="1.99")
        self.assertEqual(["start", "end", "start", "end"], self.order())
        self.assertEqual([0.5, 0.5], [e["held"][1] for e in self.starts()])
        self.pipe("run", "two", "--ram-gb", "2", want=0)
        self.assertEqual(["start", "start", "end", "end"], self.order())
        self.assertEqual([1.5, 1.5], [e["ram_gb"] for e in self.starts()], "1.5 GB stays the limit")

    def test_more_than_was_seen_is_no_fault_and_more_than_the_limit_is(self):
        self.two("ram_gb = 0.6\n")
        self.pipe("run", "a", want=0)
        self.pipe("run", "a", want=0, MB="450")   # its limit stays the same after a small run
        self.assertEqual([0.5], [e["held"][1] for e in self.starts()])
        self.assertEqual([], self.result("a")["tries"])
        self.assertGreater(self.result("a")["peak_mb"], 400)
        self.pipe("run", "a", want=0, MB="750")   # over it: ended, and run once more with half as much again
        self.assertEqual(["used more than its ram_gb = 0.6; again with 0.9 GB"], [e["message"] for e in events(self) if e["ev"] == "again"])

    def test_after_too_much_memory_a_try_holds_all_of_it(self):
        self.two("ram_gb = 0.4\n")
        self.pipe("run", "a", want=0)
        self.pipe("run", "a", want=0, MB="470")   # over 0.4 GB, under one and a half times that
        first, second = self.starts("a")
        self.assertEqual((0.4, 0.4), (first["ram_gb"], first["held"][1]))
        self.assertEqual((0.6, 0.6), (second["ram_gb"], second["held"][1]))

    def test_cores(self):
        said = 'echo "{\\"message\\": \\"cores $PIPE_CORES\\"}" >"$PIPE_REPORT"\nsleep 1\n'
        self.two("cores = 4\n", said)
        self.pipe("run", "two", "--cores", "2", want=0)
        self.assertEqual(["start", "end", "start", "end"], self.order())
        self.pipe("run", "two", "--cores", "2", want=0)
        self.assertEqual(["start", "start", "end", "end"], self.order(), "they were seen to use next to nothing")
        self.assertEqual([2, 2], [e["cores"] for e in self.starts()], "what it may use stays what it names")
        self.assertEqual(["cores 2", "cores 2"], [e["message"] for e in events(self) if e["ev"] == "end"])
        self.assertEqual([0.5, 0.5], [e["held"][0] for e in self.starts()])

    def test_the_forecast_knows_it_too(self):
        self.two()
        self.pipe("run", "two", want=0, PIPE_RAM_GB="2")
        one = self.result("a")["wall_s"] + self.result("b")["wall_s"]
        said = json.loads(self.pipe("plan", "two", "--json", want=0, PIPE_RAM_GB="1.99").stdout)
        self.assertAlmostEqual(said["seconds"]["1"], one, delta=0.11)
        said = json.loads(self.pipe("plan", "two", "--json", "--ram-gb", "2", want=0).stdout)
        self.assertLess(said["seconds"]["1"], 0.75 * one, "side by side")


class FromTheDoor(SeveralMachines):
    """A machine that was rented this morning has seen nothing: the door says what such steps took."""

    def two(self):
        self.write("run/nap.sh", "#!/bin/bash\nsleep 1\n")
        self.steps("".join(f'[step.{n}]\nrun = "run/nap.sh"\nwhy = "{n}"\nkind = "check"\nsrc = ["run/nap.sh"]\nram_gb = 1.5\n' for n in ("a", "b")) +
                   '[target.two]\nwhy = "two"\nsteps = ["a", "b"]\n')

    def order(self):
        return [e["ev"] for e in self.lines() if e["ev"] in ("start", "end")]

    def test_what_the_door_knows_is_held(self):
        self.two()
        self.door.ask_usage = lambda _, m: {"usage": {s: [20, 0.1] for s in m["steps"]}}
        self.home_run("two", "--ram-gb", "1.99")
        self.assertEqual(["start", "end", "start", "end"], self.order(), "the door cannot promise more memory than this machine has")
        self.door.cut("")
        self.home_run("two", "--ram-gb", "2", "--cores", "1", machine="two")
        self.assertEqual(["start", "start", "end", "end"], [e["ev"] for e in self.lines("two") if e["ev"] in ("start", "end")])

    def test_when_only_one_fits_the_helper_takes_the_other(self):
        self.two()
        self.door.ask_usage = lambda _, m: {"usage": {s: [20, 0.1] for s in m["steps"]}}
        h = self.helper("two", "two")
        self.home_run("two", "--ram-gb", "1.99")
        self.ended(h, "two")
        self.assertEqual({"one", "two"}, set(self.where().values()))
        self.assertEqual([0.5, 0.5], [e["held"][1] for e in self.lines() if e["ev"] == "start"])

    def test_a_door_that_does_not_know_the_question(self):
        self.two()
        self.home_run("two")
        self.assertEqual(["start", "end", "start", "end"], self.order())


if __name__ == "__main__":
    unittest.main()
