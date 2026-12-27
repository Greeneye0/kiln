# SPDX-License-Identifier: MIT
"""Engines that are killed, stopped, or run beside each other; and how steps share a machine."""
import concurrent.futures
import json
import os
import random
import signal
import subprocess
import sys
import time
import unittest

import formats
from tests.made_up import PIPE, STEPS, SmallBuild, events
from store import Store

SEED = int(os.environ.get("PIPE_TEST_SEED") or random.randrange(1 << 30))


class Killed(SmallBuild):
    KILLS = 20

    def setUp(self):
        super().setUp()
        more = "".join(f'[step.p{i}]\nrun = "run/part.sh {i}"\nwhy = "part {i}"\nkind = "{kind}"\nout = ["*"]\ndeps = {json.dumps(deps)}\n'
                       for i, kind, deps in ((1, "build", []), (2, "build", ["p1"]), (3, "pack", ["p1", "p2"]), (4, "check", ["p3"])))
        self.write("run/part.sh", '#!/bin/sh -e\nsleep 0.1\ncat "$PIPE_DEP"/*/* /dev/null | sha256sum >"$PIPE_OUT/part$1"\nsleep 0.05\necho "$1 made"\n')
        self.steps(STEPS.replace('"unit", "says"', '"unit", "says", "p4"') + more)
        self.commit("parts")

    def outcome(self, runs, store):
        """What must be the same however often the engine died: one PASS and the same bytes per step."""
        run = f"{runs}/{self.newest_run(runs)}"
        out = {}
        for n in os.listdir(f"{run}/steps"):
            with open(f"{run}/steps/{n}/result.json", encoding="utf-8") as f:
                r = formats.check_result(json.load(f))
            self.assertEqual("PASS", r["verdict"], r)
            out[r["step"]] = (r["key"], r["digest"])
        s = Store(store)
        for base, _, files in os.walk(f"{store}/blob"):
            for n in files:
                self.assertIsNotNone(s.get(n), "a half-written blob is in the store")
        done = [e for e in formats.Journal.read(f"{run}/journal.jsonl") if e["ev"] == "done"]
        self.assertEqual(1, len(done))
        return out

    def test_at_twenty_random_moments(self):
        rng = random.Random(SEED)
        began = time.monotonic()
        self.pipe("run", "all", want=0)
        whole = time.monotonic() - began
        want = self.outcome(self.runs, self.store)
        self.assertEqual(8, len(want))

        def one(i, after):
            env = self.env(PIPE_STORE=f"{self.home}/s{i}", PIPE_RUNS=f"{self.home}/r{i}")
            argv = [sys.executable, f"{PIPE}/pipe", "run", "all"]
            p = subprocess.Popen(argv, cwd=self.repo, env=env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            time.sleep(after)
            hit = p.poll() is None
            p.kill()
            p.wait()
            r = subprocess.run(argv, cwd=self.repo, env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, timeout=60)
            self.assertEqual(0, r.returncode, r.stdout)
            self.assertEqual(want, self.outcome(env["PIPE_RUNS"], env["PIPE_STORE"]))
            return hit, "goes on with run" in r.stdout

        moments = [rng.uniform(0.1, whole * 1.1) for _ in range(self.KILLS)]
        with self.subTest(seed=SEED), concurrent.futures.ThreadPoolExecutor(4) as pool:
            got = list(pool.map(one, range(self.KILLS), moments))
            self.assertGreaterEqual(sum(hit for hit, _ in got), self.KILLS * 0.6, "most kills must hit a running engine")
            self.assertGreaterEqual(sum(on for _, on in got), 3, "some runs must have gone on in the middle")

    def test_killed_before_it_had_a_plan(self):
        self.one("echo done", "")
        self.pipe("run", "x", want=0)
        run = self.newest_run()
        for n in ("plan.json", "journal.jsonl"):
            os.unlink(f"{self.runs}/{run}/{n}")
        self.assertIn("no run in", self.pipe("status", want=4).stdout)
        self.pipe("run", "x", want=0)
        self.assertEqual([run], [n for n in os.listdir(self.runs) if n != ".lock"], "the folder without a plan is taken over")
        self.assertIn("GREEN  1 of 1", self.pipe("status", want=0).stdout)

    def begun(self, *args, until, **env):
        """An engine that runs, once the file `until` is there."""
        p = subprocess.Popen([sys.executable, f"{PIPE}/pipe", "run", *args], cwd=self.repo, env=self.env(**env), stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        self.addCleanup(lambda: (p.kill(), p.wait()))
        end = time.monotonic() + 30
        while not os.path.exists(until):
            self.assertLess(time.monotonic(), end, "it never came so far")
            time.sleep(0.02)
        return p

    def test_a_red_try_is_not_forgotten(self):
        for how, code in ((signal.SIGKILL, -9), (signal.SIGINT, 5)):
            with self.subTest(how):
                at = f"{self.home}/{how.name}"
                os.makedirs(at)
                self.one(f"""n=$(ls {at} | wc -l); touch {at}/$n; echo "try $n"
                             case $n in 0) exit 1;; 1) touch {at}/ready; sleep 300;; esac""", "")
                p = self.begun("x", until=f"{at}/ready")
                self.assertRegex(self.pipe("log", "x", want=0).stdout, "^try 1\npipe: it has not ended; this is what it printed so far")
                p.send_signal(how)
                self.assertEqual(code, p.wait(20))
                out = self.pipe("run", "x", want=2).stdout
                self.assertIn("red, then green with the same inputs. First: exit 1", out)
                self.assertEqual(["FAIL", "PASS", "UNSURE"], [t["verdict"] for t in self.result("x")["tries"]] + [self.result("x")["verdict"]])

    def test_the_last_run_by_its_number(self):
        self.one("exit 1")
        self.pipe("run", "x", want=1)
        first = self.newest_run()
        self.pipe("run", "x", want=1)
        os.utime(f"{self.runs}/{first}/plan.json", (time.time() + 99, time.time() + 99))  # the clock was set back since
        self.pipe("run", "x", want=1)
        self.assertEqual([first, first[:-1] + "2", first[:-1] + "3"], sorted(n for n in os.listdir(self.runs) if n != ".lock"))

    def test_what_a_killed_engine_left_is_cleared_by_the_next_run(self):
        self.one(f"touch {self.home}/ready; sleep 300")
        p = self.begun("x", until=f"{self.home}/ready")
        left = f"{self.runs}/{self.newest_run()}"
        self.assertTrue(os.path.exists(f"{left}/src/run/x.sh"))
        p.kill()
        p.wait()
        for _ in range(20):  # its watchers may need a moment to end the step
            self.pipe("run", "header", want=0)
            if not os.path.exists(f"{left}/src"):
                break
        self.assertEqual([], [d for d in ("src", "work", "in", "whole") if os.path.exists(f"{left}/{d}")])
        self.assertTrue(os.path.exists(f"{left}/journal.jsonl"))

    def test_stopped_by_a_person(self):
        self.one("sleep 300", "")
        p = subprocess.Popen([sys.executable, f"{PIPE}/pipe", "run", "x"], cwd=self.repo, env=self.env(), stdout=subprocess.PIPE, text=True)
        while not (os.path.exists(self.runs) and any(e["ev"] == "start" for r in os.listdir(self.runs) if r != ".lock" for e in events(self, r))):
            time.sleep(0.02)
        p.send_signal(signal.SIGINT)
        out, _ = p.communicate(timeout=20)
        self.assertEqual(5, p.returncode, out)
        self.assertRegex(out, r"STOPPED  1 of 1 ")
        self.assertIn("the same command again goes on where it was", out)


class Beside(SmallBuild):
    def both(self, *targets):
        argv = [sys.executable, f"{PIPE}/pipe", "run"]
        ps = [subprocess.Popen([*argv, t], cwd=self.repo, env=self.env(), stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True) for t in targets]
        return [(p.communicate(timeout=60)[0], p.returncode) for p in ps]

    def test_the_same_target_twice(self):
        self.one("sleep 1.5; echo done", "")
        got = self.both("x", "x")
        self.assertEqual([0, 0], [rc for _, rc in got], got)
        self.assertEqual(1, sum("does this already: following it" in out for out, _ in got), got)
        self.assertEqual(2, sum("GREEN  1 of 1" in out for out, _ in got), got)

    def test_two_targets_that_need_the_same_build(self):
        self.write("run/header.sh", '#!/bin/sh -e\nsleep 1\necho "#define VALUE $(cat src/value.txt)" >"$PIPE_OUT/value.h"\n')
        got = self.both("prog", "says")
        self.assertEqual([0, 0], [rc for _, rc in got], got)
        made = [e["step"] for r in os.listdir(self.runs) if r != ".lock" for e in events(self, r) if e["ev"] == "start"]
        self.assertEqual(["header", "prog", "says"], sorted(made), "each build is made once")

    def test_how_steps_share_cores_and_memory(self):
        names = iter("abcd")

        def overlap(fields, *args):
            n = next(names)   # other steps each time: of those that ran before, the engine would hold what they took, not what they name
            self.write("run/nap.sh", "#!/bin/sh\nsleep 0.3\n")
            self.steps("".join(f'[step.{n}{i}]\nrun = "run/nap.sh"\nwhy = "{i}"\nkind = "check"\n{fields}\n' for i in range(4)) +
                       '[target.t]\nwhy = "t"\nsteps = [' + ", ".join(f'"{n}{i}"' for i in range(4)) + ']\n')
            self.pipe("run", "t", *args, want=0)
            most = now = 0
            for e in events(self):
                now += {"start": 1, "end": -1}.get(e["ev"], 0)
                most = max(most, now)
            return most, {e["cores"] for e in events(self) if e["ev"] == "start"}
        self.assertEqual((4, {1}), overlap("", "--cores", "4", "--ram-gb", "1"))
        self.assertEqual((2, {1}), overlap("", "--cores", "4", "--ram-gb", "0.5"))
        self.assertEqual((1, {2}), overlap("cores = 8", "--cores", "2", "--ram-gb", "1"))
        self.assertEqual((2, {2, 3}), overlap("cores = 3", "--cores", "4", "--ram-gb", "1"))

    def test_the_longest_way_first(self):
        self.write("run/nap.sh", "#!/bin/sh\nsleep 0.05\n")
        self.steps("".join(f'[step.{n}]\nrun = "run/nap.sh"\nwhy = "{n}"\nkind = "check"\nest_s = {est}\ndeps = {json.dumps(deps)}\n'
                           for n, est, deps in (("short", 1, []), ("long", 9, []), ("head", 2, []), ("tail", 20, ["head"]))) +
                   '[target.t]\nwhy = "t"\nsteps = ["short", "long", "tail"]\n')
        self.pipe("run", "t", "--cores", "1", want=0)
        self.assertEqual(["head", "tail", "long", "short"], [e["step"] for e in events(self) if e["ev"] == "start"])


    def test_a_wide_step_gets_its_turn(self):
        """head -> wide has the longest way, but while it waits for head, small steps fill the machine and end one at a time."""
        self.write("run/nap.sh", '#!/bin/sh\nsleep "$1"\n')
        naps = 24
        self.steps("".join(f'[step.{n}]\nrun = "run/nap.sh {s}"\nwhy = "{n}"\nkind = "check"\nest_s = {est}\ncores = {c}\nram_gb = 0.1\n{more}\n' for n, s, est, c, more in (
            ("head", 0.2, 1, 1, ""), ("wide", 0.1, 90, 4, 'deps = ["head"]'), *((f"n{i}", 0.4 + 0.05 * (i % 5), 5, 1, "") for i in range(naps)))) +
            '[target.t]\nwhy = "t"\nsteps = ["wide", ' + ", ".join(f'"n{i}"' for i in range(naps)) + "]\n")
        r = self.changed_pipe("execute.PATIENCE_S = 0.3", "run", "t", "--cores", "4", "--ram-gb", "8")
        self.assertEqual(0, r.returncode, r.stdout)
        order = [e["step"] for e in events(self) if e["ev"] == "start"]
        self.assertLess(order.index("wide"), naps * 0.75, order)


class Rules(unittest.TestCase):
    """The retry rule and the meaning of an end, without a process."""

    def decide(self, *tries, kind="check"):
        from execute import decide
        return decide(kind, [{"verdict": v, "view": w, "message": "m"} for v, w in tries])[:2]

    def test_what_follows(self):
        P, F, I = "PASS", "FAIL", "INFRA"
        d, w = "declared", "whole"
        for tries, want in (([(P, d)], ("end", P)), ([(F, d)], ("again", w)), ([(F, d), (F, w)], ("end", F)), ([(F, d), (P, w)], ("again", d)),
                            ([(F, d), (P, w), (P, d)], ("end", "UNSURE")), ([(F, d), (P, w), (F, d)], ("end", "BROKEN")),
                            ([(I, d)], ("again", d)), ([(I, d), (I, d)], ("again", d)), ([(I, d)] * 3, ("end", I)), ([(I, d), (P, d)], ("end", P)),
                            ([(F, d), (I, w)], ("again", w)), ([(F, d), (I, w), (F, w)], ("end", F)), ([("BROKEN", d)], ("end", "BROKEN")),
                            ([(F, d), (I, w), (I, w), (I, w)], ("end", F)), ([(F, d), ("UNSURE", w)], ("end", F)),
                            ([(F, d), (P, w), ("UNSURE", d)], ("end", "UNSURE")), ([(F, d), (P, w), (I, d), (I, d), (I, d)], ("end", "UNSURE")),
                            ([("UNSURE", d)], ("end", "UNSURE")), ([("STOPPED", d)], ("end", "STOPPED"))):
            with self.subTest(tries):
                self.assertEqual(want, self.decide(*tries))
        U = "UNSURE"
        for tries, want in (([(U, d)], ("again", d)), ([(U, d), (P, d)], ("end", P)), ([(U, d), (U, d)], ("end", U)), ([(U, d), (F, d)], ("again", w)),
                            ([(U, d), (F, d), (U, w)], ("end", F)), ([(U, d), (F, d), (P, w), (P, d)], ("end", U)), ([(F, d), (U, w)], ("end", F)),
                            ([(I, d), (U, d)], ("again", d)), ([(U, d), (I, d)], ("again", d)), ([(U, d), (I, d), (U, d)], ("end", U))):
            with self.subTest(tries, kind="lab"):
                self.assertEqual(want, self.decide(*tries, kind="lab"))
        self.assertEqual(("end", F), self.decide((F, d), kind="effect"))
        self.assertEqual(("end", I), self.decide((I, d), kind="effect"))

    def test_what_an_end_means(self):
        from execute import Ended, judge
        limits = type("L", (), {"ram_gb": 2, "limit_s": 5})
        for ended, report, want in ((Ended("exit", 0), {}, "PASS"), (Ended("exit", 3), {}, "FAIL"), (Ended("disk", 1), {}, "INFRA"),
                                    (Ended("exit", 0), {"tests": {"run": 0, "skipped": 2}}, "UNSURE"), (Ended("exit", 0), {"tests": {"run": 1, "skipped": 2}}, "PASS"),
                                    (Ended("memory", None), {}, "INFRA"), (Ended("machinery", None, note="x"), {}, "INFRA"),
                                    (Ended("limit", None), {"verdict": "PASS"}, "FAIL"), (Ended("signal", None, signal=6), {}, "FAIL"),
                                    (Ended("exit", 1, undeclared=("a",)), {}, "BROKEN"), (Ended("stopped", None), {}, "STOPPED")):
            with self.subTest(ended):
                self.assertEqual(want, judge(ended, report, limits)[0])


if __name__ == "__main__":
    unittest.main()
