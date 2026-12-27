# SPDX-License-Identifier: MIT
"""Hold the cores and memory steps have used, with enough room for any one of them to grow."""
import dataclasses
import json
from pathlib import Path
import re
import unittest
from unittest import mock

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

    def test_pressure_on_a_helper(self):
        import far
        import types
        import work
        task = types.SimpleNamespace(step=STEP, next=("declared", 1.0))
        helper = far.Helper("other", dict(id="1", cores=16, ram_gb=27, offers=[], kinds=["check"], pressure=True))
        self.assertIsNone(helper.room(task, None), "do not send work during a low-memory heartbeat")
        self.assertIsNotNone(helper.room(task, None, empty=True), "the helper can run it later")
        e, line = mock.Mock(), mock.Mock()
        e.machine.memory.return_value = (0.1, True)
        e.stop.wait.return_value = True
        e.asks.return_value = ""
        worker = work.Worker(e, line, None, [STEP], {"check"}, say=lambda _: None)
        with mock.patch.object(worker, "_refuse", return_value=""):
            worker._one(dict(n=1, step=STEP.name, key="k", ram_gb=6, cores=1))
        e.stop.wait.assert_called_once()
        e.tried.assert_not_called()

    def test_pressure_accounts_for_reclaimable_file_cache_and_ancestors(self):
        import runs
        groups = {"job": {"memory.max": "1000", "memory.current": "925", "memory.stat": "active_file 25\n"},
                  "all": {"memory.max": "5000", "memory.current": "4501"}}
        m = runs.Machine(1, 1)
        with mock.patch.object(runs, "_groups", return_value=list(groups)), \
             mock.patch.object(runs, "_group_text", side_effect=lambda g, n: groups[g].get(n, "")):
            self.assertTrue(m.memory()[1], "the parent has under ten percent left")
            groups["all"]["memory.current"] = "4500"
            self.assertFalse(m.memory()[1], "exactly ten percent on both")
            groups["job"]["memory.current"] = "926"
            self.assertTrue(m.memory()[1])
        with mock.patch.object(runs, "_groups", return_value=[]), mock.patch.object(m, "_mem", side_effect={"MemTotal": 1000, "MemAvailable": 99}.get):
            self.assertTrue(m.memory()[1])

    def test_a_helper_that_other_people_use_measures_no_time(self):
        import far
        import types
        import work
        steps = [STEP, dataclasses.replace(STEP, name="clock", cls="timing")]
        e = types.SimpleNamespace(machine=types.SimpleNamespace(cls="c", offers=lambda _: True), cores=16, ram_gb=27)
        abouts = [work.Worker(e, None, None, steps, {"check"}, timing=timing).about for timing in (True, False)]
        self.assertNotIn("timing", abouts[0], "ordinary helpers say exactly what older ones did")
        abouts.append({**abouts[0], "timing": True})
        rooms = [[bool(far.Helper("other", a).room(types.SimpleNamespace(step=s, next=("declared", 1.0)), (1, 0.1), empty=empty)) for s in steps] for a in abouts for empty in (True, False)]
        self.assertEqual([[True, True]] * 2 + [[True, False]] * 2 + [[True, True]] * 2, rooms)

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

    def test_pressure_delays_even_the_first_start(self):
        self.one(f"test -e {self.home}/enough", "ram_gb = 1")
        r = self.changed_pipe(f"import runs, pathlib; busy = iter([True, True]); "
                              f"runs.Machine.memory = lambda m: (0.1, True) if next(busy, False) else (4, pathlib.Path('{self.home}/enough').touch() or False)",
                              "run", "x", "--ram-gb", "2")
        self.assertEqual(0, r.returncode, r.stdout)
        self.assertEqual([], self.result("x")["tries"])

    def test_losing_memory_to_the_machine_gets_a_full_reservation_and_a_real_answer(self):
        # A real SIGKILL of the first try, with just the kernel's counters simulated. Never exhaust a shared machine.
        marker = Path(self.home) / "lose"
        self.one(f"if [ -e {marker} ]; then kill -KILL $$; fi\nsleep 0.15", "ram_gb = 1.5")
        self.pipe("run", "x", want=0)
        marker.touch()
        (Path(self.home) / "supervise.py").write_text(f"""
import sys, pathlib
sys.path.insert(0, {execute.HERE!r})
import supervise
class Counters(supervise.Group):
    def killed_for_memory(self):
        path = pathlib.Path({str(marker)!r})
        if not path.exists():
            return ""
        path.unlink()
        self.folder = "scope"
        self._read = lambda _: {{"oom_kill": "1", "oom": "0"}}
        return super().killed_for_memory()
supervise.Group = Counters
supervise.main()
""", encoding="utf-8")
        r = self.changed_pipe(f"execute.HERE = {self.home!r}", "run", "x", "--ram-gb", "2", PIPE_SCOPES="none")
        self.assertEqual(0, r.returncode, r.stdout)
        self.assertEqual([(1.5, 0.5), (1.5, 1.5)], [(e["ram_gb"], e["held"][1]) for e in self.starts()])
        self.assertEqual("PASS", self.result("x")["verdict"])
        self.assertEqual(["INFRA"], [t["verdict"] for t in self.result("x")["tries"]])

    def test_a_container_sets_its_scores_itself(self):
        """Its first program (pipeline/image/tools/enter) gives the step 500 and goes back to 0. After `docker run --oom-score-adj N`
        the kernel refuses everything below N, and no container came past its start (12-26)."""
        import seal
        import threading
        here = self.home
        limits = execute.Limits(cores=1, ram_gb=1, limit_s=1, env={}, caches={}, log=f"{here}/log", tmp=here, home=here,
                                report=f"{here}/r", stop=threading.Event())
        docker = seal.Seal.__new__(seal.Seal)
        docker.image, docker.parent = "test", []
        cmd = docker._command("test", STEP, execute.View(here, here, here), here, limits, here, trace=False)
        self.assertNotIn("--oom-score-adj", cmd)
        enter = Path(__file__).resolve().parents[3] / "pipeline/image/tools/enter"
        scores = [int(x) for x in re.findall(r"^\s+rather\((\d+)\)", enter.read_text(encoding="utf-8"), re.M)]
        self.assertEqual([500, 0], scores)

    def test_only_the_step_gets_the_higher_oom_score(self):
        self.one(f"""p=$$
for who in step watcher keeper engine; do
    cat /proc/$p/oom_score_adj >>{self.home}/scores
    p=$(awk '{{print $4}}' /proc/$p/stat)
done""")
        self.pipe("run", "x", want=0, PIPE_SCOPES="none")
        with open(f"{self.home}/scores", encoding="ascii") as scores:
            step, watcher, keeper, engine = map(int, scores)
        self.assertGreater(step, max(watcher, keeper, engine))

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
        self.door.another_run()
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
