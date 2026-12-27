# SPDX-License-Identifier: MIT
"""What a command can add to a run (tools/pipe/publish.py does): private values, a question before each step, exceptions written down before."""
import contextlib
import fcntl
import importlib.machinery
import importlib.util
import io
import os
import tempfile
import unittest
from unittest.mock import patch

from tests.made_up import PIPE, SmallBuild, events

import formats
import keys
import runs as runs_


def pipe_module():
    loader = importlib.machinery.SourceFileLoader("pipe_program", f"{PIPE}/pipe")
    m = importlib.util.module_from_spec(importlib.util.spec_from_loader("pipe_program", loader))
    loader.exec_module(m)
    return m


class Hooks(SmallBuild):
    def start(self, target, **asks):
        """The engine started from inside this process, with a command's own functions."""
        pipe, out, was = pipe_module(), io.StringIO(), os.getcwd()
        os.chdir(self.repo)
        try:
            with patch.dict(os.environ, self.env(), clear=True), contextlib.redirect_stdout(out), pipe.Loaded([]) as l:
                code, run = pipe.start(l, runs_.Machine(), target, **asks)
                os.close(run.lock)  # a command that ends does that
        finally:
            os.chdir(was)
        return code, run, out.getvalue()

    def test_a_private_value_shows_nowhere(self):
        self.one('test "$SECRET_PLACE" = here-it-is\n', 'private = ["SECRET_PLACE"]')
        self.assertIn("SECRET_PLACE is not set", self.pipe("plan", "x", want=3).stdout)
        self.assertIn("SECRET_PLACE is not set", self.pipe("run", "x", want=3).stdout)
        self.pipe("run", "x", want=0, SECRET_PLACE="here-it-is")
        key = self.result("x")["key"]
        self.pipe("run", "x", want=1, SECRET_PLACE="elsewhere")
        self.assertEqual(key, self.result("x")["key"], "the value must not be in the key")
        for top in (self.store, self.runs):
            for base, _, files in os.walk(top):
                for n in files:
                    with open(f"{base}/{n}", "rb") as f:
                        self.assertNotIn(b"here-it-is", f.read(), f"{base}/{n}")

    def test_where_private_is_refused(self):
        for fields, needle in (('kind = "build"\nout = ["y"]\nprivate = ["A"]', "private is only for kinds that always run"), ('private = ["PIPE_A"]', "none that begins with PIPE_"),
                               ('env = ["A"]\nprivate = ["A"]', "or is in env too"), ('private = "A"', "private must be a list of texts")):
            with self.subTest(fields):
                kind = "" if "kind" in fields else 'kind = "check"\n'
                self.write("run/x.sh", "#!/bin/sh\n")
                self.steps(f'[step.x]\nrun = "run/x.sh"\nwhy = "x"\n{kind}{fields}\n')
                self.assertIn(needle, self.pipe("plan", "x", want=4).stdout)

    def test_before_stops_the_run_and_after_hears_every_end(self):
        ended = []
        code, run, out = self.start("all", before=lambda s: "somebody said wait" if s.name == "prog" else "", after=lambda s, v: ended.append((s.name, v)))
        self.assertEqual(formats.EXIT["STOPPED"], code)
        self.assertIn("somebody said wait", out)
        self.assertIn(("header", "PASS"), ended)
        self.assertNotIn("prog", {e["step"] for e in events(self) if e["ev"] == "start"})
        for n in os.listdir(f"{self.store}/lock"):   # one that is kept would let every other engine of this machine wait for it
            with open(f"{self.store}/lock/{n}", "rb") as f:
                fcntl.flock(f, fcntl.LOCK_EX | fcntl.LOCK_NB)
        code, again, _ = self.start("all", after=lambda s, v: ended.append((s.name, v)))
        self.assertEqual((0, run.name), (code, again.name), "the same command goes on with the stopped run")
        self.assertIn(("says", "PASS"), ended)

    def test_an_exception_written_down_before(self):
        self.one("""echo '{"findings": [{"file": "a.so", "message": "too new"}], "message": "1 file"}' >"$PIPE_REPORT"; exit 1\n""")
        asked = []

        def excuse(result, findings):
            asked.append((result["step"], result["verdict"], findings))
            return {"reason": "a.so may be", "by": "the list"}
        code, run, out = self.start("x", excuse=excuse)
        self.assertEqual(0, code, out)
        self.assertEqual([("x", "FAIL", [{"file": "a.so", "message": "too new"}])], asked, "only what the step itself found")
        self.assertIn("accepted  x: a.so may be (the list)", self.pipe("status", want=0).stdout)
        self.assertIn("pipe: a.so: too new", self.pipe("log", "x", want=0).stdout)
        self.assertEqual("FAIL", run.result("x")["verdict"], "the result stays what it is")
        code, _, _ = self.start("x", excuse=lambda *_: None)
        self.assertEqual(1, code)

    def test_what_only_one_of_two_red_tries_found(self):
        """Nobody accepts what they were not asked about: a finding of the first try, a check that was cut off, a red try without a word."""
        say = """echo '{"findings": [%s]}' >"$PIPE_REPORT"\n"""
        a, b = ('{"file": "%s.so", "message": "too new"}' % x for x in "ab")
        first = f'[ -e "{self.home}/first" ] || {{ touch "{self.home}/first"; %s }}\n'
        for body, want, more in ((first % (say % f"{a}, {b}" + "exit 1;") + say % a + "exit 1\n", ["a.so", "b.so"], ""),
                                 (first % "exit 1;" + say % a + "exit 1\n", [], ""),
                                 (say % a + "sleep 30\n", [], "limit_s = 1"),
                                 (say % a + "exit 139\n", [], "")):
            with self.subTest(body):
                if os.path.exists(f"{self.home}/first"):
                    os.unlink(f"{self.home}/first")
                self.one(body, more)
                asked = []
                self.start("x", excuse=lambda _, findings: asked.append(sorted(f["file"] for f in findings)))
                self.assertEqual([want], asked)
                self.assertIn("a.so", {f.get("file") for f in self.result("x")["findings"]})

    def test_two_runs_of_the_same_files_told_apart(self):
        names = {self.start("unit", more=m)[1].name for m in ("a", "b")}
        self.assertEqual(2, len({n.rpartition("-")[0] for n in names}))

    def test_a_commit_that_is_not_checked_out(self):
        first = self.git("rev-parse", "HEAD")
        self.write("src/value.txt", "43\n")
        self.commit("second")
        with tempfile.TemporaryDirectory() as scratch:
            t = keys.Tree.at(self.repo, first, scratch)
            self.assertEqual((first, b"42\n", False), (t.commit, t.read("src/value.txt"), t.dirty))
            with self.assertRaisesRegex(formats.PipeError, "is not in .*git fetch"):
                keys.Tree.at(self.repo, "0" * 40, scratch)


if __name__ == "__main__":
    unittest.main()
