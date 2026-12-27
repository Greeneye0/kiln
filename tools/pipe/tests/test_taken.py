# SPDX-License-Identifier: MIT
"""A green check answers again for the same inputs and programs without running: which ones do (keys.takeable), and which answers
are believed (execute.doubt)."""
import datetime
import json
import os
import unittest

from tests.made_up import SmallBuild, events
from tests.made_up_door import SeveralMachines

from formats import EXIT

PURE = 'class = "pure"\n'
# What a check says about itself comes from files that are in no key, as when a test reads one that no step names
SCRIPT = '''\
n=$(cat HOME/count 2>/dev/null || echo 3)
said=$(cat HOME/said 2>/dev/null || true)
if [ "$said" ]; then said=", \\"message\\": \\"$said\\""; fi
printf '{"tests": {"run": %s, "skipped": 0}%s}' "$n" "$said" >"$PIPE_REPORT"
[ ! -e HOME/red ]
'''


class HostChecks(SmallBuild):
    def test_a_host_read_can_turn_a_green_red_with_the_same_key(self):
        self.one(SCRIPT.replace("HOME", self.home), PURE)
        self.pipe("run", "x", want=0)
        key = self.result("x")["key"]
        with open(f"{self.home}/red", "w", encoding="utf-8"):
            pass
        self.pipe("run", "x", want=EXIT["FAIL"])
        self.assertEqual(key, self.result("x")["key"])

    def test_an_undeclared_program_is_not_covered_by_needs(self):
        path = f"{self.home}/bin:{os.environ['PATH']}"
        self.one("outside-tool", PURE)
        os.mkdir(f"{self.home}/bin")
        for rc in (0, 1):
            with open(f"{self.home}/bin/outside-tool", "w", encoding="utf-8") as f:
                f.write(f"#!/bin/sh\nexit {rc}\n")
            os.chmod(f"{self.home}/bin/outside-tool", 0o755)
            self.pipe("run", "x", PATH=path, want=rc)


class Taken(SmallBuild):
    """Simulate a runner that confines checks, to exercise the store protocol independently of the host prohibition."""

    def pipe(self, *args, want=None, **env):
        r = self.changed_pipe("import keys; keys.takeable = keys.comparable", *args, **env)
        if want is not None:
            self.assertEqual(want, r.returncode, r.stdout)
        return r

    def check(self, fields=PURE):
        self.one(SCRIPT.replace("HOME", self.home), fields)

    def said(self, name, text=None):
        path = f"{self.home}/{name}"
        if text is None:
            os.unlink(path)
            return
        with open(path, "w", encoding="utf-8") as f:
            f.write(text)

    def again(self, *words, want=0, **env):
        """Runs the check. True if it really ran."""
        self.out = self.pipe("run", "x", *words, want=want, **env).stdout
        return "x" in [e["step"] for e in events(self) if e["ev"] == "start"]

    def test_a_green_check_is_taken(self):
        self.check()
        self.assertTrue(self.again())
        self.assertFalse(self.again())
        took = [e for e in events(self) if e["ev"] == "take" and e["step"] == "x"]
        self.assertEqual("box", took[0]["from"]["machine"])
        self.assertIn("1 check not run again, green before: 1 from ", self.out)
        self.assertNotIn("from the store: pipe log", self.out, "it is no warning")
        self.assertFalse(self.again(), "a taken answer is kept by nobody: the real one still answers")
        self.assertTrue(self.again("--fresh"))

    def test_the_key_of_a_taken_check_can_be_worked_out_again(self):
        """A release counts a full check only if every key in it comes out again (known.py)."""
        import graph
        import keys
        import known
        import runs
        import store
        self.check()
        self.assertTrue(self.again())
        self.assertFalse(self.again())
        tree = keys.Tree.of(self.repo)
        self.addCleanup(tree.close)
        steps = [graph.load(tree, {}).steps["x"]]
        rows = known.rows_of(runs.Run(f"{self.runs}/{self.newest_run()}"), store.Store(self.store), steps)
        self.assertEqual(([], []), known.again(steps, tree, {}, rows, "the run"))
        self.assertEqual((False, "box"), (rows["x"]["built"], rows["x"]["reused_from"]["machine"]))

    def test_again_checks_runs_it_and_still_takes_what_was_built(self):
        self.check(PURE + 'deps = ["prog"]\n')
        self.assertTrue(self.again())
        self.assertTrue(self.again("--again-checks"))
        self.assertEqual({"header", "prog"}, {e["step"] for e in events(self) if e["ev"] == "take"})

    def test_full_and_final_checks_run_even_with_a_reusable_answer(self):
        self.write("run/verdict.sh", "#!/bin/sh\nexit 0\n")
        self.write("pipeline/checks/x.toml", """schema = 1
[check.verdict]
run = "run/verdict.sh"
why = "a check"
class = "pure"
tier = "full"
owner = "o"
protects = "p"
""")
        for args, env in ((["--tier", "full"], {}), (["verdict"], {"PIPE_TRUST": "release"})):
            self.pipe("run", "verdict", want=0, **env)
            self.pipe("run", "verdict", want=0, **env)
            self.assertIsNotNone(self.result("verdict")["reused_from"])
            self.pipe("check", *args, want=0, **env)
            self.assertIsNone(self.result("verdict")["reused_from"])

    def test_only_a_check_that_says_it_is_pure(self):
        for what, fields in (("says nothing", ""), ("measures time", 'class = "timing"\n'), ("uses the network", 'class = "network"\n'),
                             ("has a value of the machine", PURE + 'private = ["SECRET"]\n'),
                             ("needs what nobody can ask for its version", PURE + 'needs = ["sh"]\n')):
            with self.subTest(what):
                self.check(f'{fields}env = ["WHICH"]\n')
                env = {"WHICH": what, "SECRET": "s"}
                self.assertTrue(self.again(**env))
                self.assertTrue(self.again(**env))

    def test_only_a_clean_pass(self):
        self.check()
        self.said("said", "left out: the signatures")
        self.assertTrue(self.again())
        self.assertTrue(self.again(), "it did not check everything")
        self.said("said")
        self.said("red", "")
        self.assertTrue(self.again(want=EXIT["FAIL"]))
        self.said("red")
        self.assertTrue(self.again(), "it was red")
        self.assertTrue(self.again(), "the pass after a red one says so, and does not answer")

    def test_an_answer_holds_for_fourteen_days(self):
        self.check()
        self.assertTrue(self.again())
        key = self.result("x")["key"]
        path = f"{self.store}/rec/x/{key}.json"
        for days, ran in ((13, False), (15, True)):
            with self.subTest(days=days):
                with open(path, encoding="utf-8") as f:
                    r = json.load(f)
                then = datetime.datetime.now(datetime.timezone.utc) - datetime.timedelta(days=days)
                r["began"] = then.isoformat(timespec="seconds").replace("+00:00", "Z")
                with open(path, "w", encoding="utf-8") as f:
                    json.dump(r, f)
                self.assertEqual(ran, self.again())
        self.assertFalse(self.again(), "the run for real counts from its own day")

    def test_other_programs_give_other_answers(self):
        os.makedirs(f"{self.home}/bin")
        with open(f"{self.home}/bin/glslc", "w", encoding="utf-8") as f:
            f.write(f"#!/bin/sh\ncat {self.home}/glslc-version\n")
        os.chmod(f"{self.home}/bin/glslc", 0o755)
        path = f"{self.home}/bin:{os.environ['PATH']}"
        self.check(PURE + 'needs = ["glslc"]\n')
        self.said("glslc-version", "1\n")
        self.assertTrue(self.again(PATH=path))
        self.assertFalse(self.again(PATH=path))
        key = self.result("x")["key"]
        self.said("glslc-version", "2\n")
        self.assertTrue(self.again(PATH=path))
        self.assertEqual(key, self.result("x")["key"], "the key is worked out on machines with other programs too (known.py, helpers)")
        self.assertFalse(self.again(PATH=path))

    def test_a_check_in_quarantine_runs(self):
        self.check()
        today = datetime.date.today()
        self.write("pipeline/checks/quarantine.toml", f'''
            schema = 1
            [[quarantine]]
            step = "x"
            owner = "o"
            reason = "it fails now and then"
            since = {today}
            until = {today + datetime.timedelta(days=7)}
            ''')
        self.assertTrue(self.again())
        self.assertTrue(self.again())
        # one that reads the file says something else on another day, so it runs too, whatever it is called
        self.one(SCRIPT.replace("HOME", self.home), PURE + 'src = ["pipeline/checks/quarantine.toml"]\n', name="y")
        for _ in range(2):
            self.pipe("run", "y", want=0)
            self.assertIn("y", [e["step"] for e in events(self) if e["ev"] == "start"])

    def test_some_run_all_the_same_and_fewer_tests_are_seen(self):
        self.check()
        self.assertTrue(self.again())
        self.assertTrue(self.again(PIPE_SAMPLE="100"), "drawn")
        self.said("count", "2")
        self.assertFalse(self.again())
        self.assertTrue(self.again(want=EXIT["UNSURE"], PIPE_SAMPLE="100"))
        self.assertIn("fewer tests than the same inputs gave before: 2 run and 0 skipped now, 3 and 0 on box", self.out)
        self.assertTrue(self.again(), "and no old green answers for it any more")


class OnAnotherMachine(SeveralMachines):
    def setUp(self):
        super().setUp()
        with open(f"{self.repo}/pipeline/steps.toml", encoding="utf-8") as f:
            text = f.read()
        self.write("pipeline/steps.toml", text.replace('kind = "check"\n', 'kind = "check"\nclass = "pure"\n'))
        # Same simulated confinement as Taken, in both machines' copies of the engine.
        with open(f"{self.repo}/tools/pipe/keys.py", "a", encoding="utf-8") as f:
            f.write("\ntakeable = comparable\n")
        self.commit("pure checks")

    def test_a_new_machine_runs_no_green_check(self):
        self.home_run()
        kept = {n.split("/")[1] for n in self.bucket.objects if n.startswith("rec/")}
        self.assertEqual({"header", "prog", "says", "unit"}, kept)
        self.door.another_run()
        self.home_run(machine="two")
        took = {e["step"]: e["from"]["machine"] for e in self.lines("two") if e["ev"] == "take"}
        self.assertEqual({"header": "one", "prog": "one", "says": "one", "unit": "one"}, took)
        self.assertEqual({}, self.where("two"))

    def test_a_newer_red_answer_from_elsewhere_counts(self):
        self.home_run()
        says = self.made()["says"]
        self.door.another_run()
        self.door.red = [{**says, "verdict": "FAIL", "exit": 1, "machine": "three", "began": "2999-01-01T00:00:00Z"}]
        self.home_run()
        self.assertEqual({"says": "one"}, self.where())


if __name__ == "__main__":
    unittest.main()
