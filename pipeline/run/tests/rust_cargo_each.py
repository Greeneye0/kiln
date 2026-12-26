# SPDX-License-Identifier: MIT
"""cargo-each.sh with a made-up cargo: every command runs, a red one stays red whatever comes after it, and the report names the red tests."""
import json
import os
import subprocess
import tempfile
import unittest

RUN = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
CARGO = r'''#!/bin/bash
echo "$*" >>"$CALLS"
case "$*" in
  *fetch*) ;;
  *"-p broken"*) echo "error[E0425]: cannot find value"; exit 101 ;;
  *"-p red"*) cat <<'T'

running 4 tests
test a::fine ... ok
test a::left_out ... ignored, needs a game
a child writes here: test a::slow ... FAILED
test b::other ... FAILED

failures:

---- a::slow stdout ----
thread 'a::slow' panicked at src/a.rs:9:5:
took 301 ms

---- b::other stdout ----
left: 1

failures:
    a::slow
    b::other

test result: FAILED. 1 passed; 2 failed; 1 ignored; 0 measured; 7 filtered out; finished in 0.31s
T
  exit 101 ;;
  *) printf '\nrunning 2 tests\ntest c ... ok\ntest d ... ok\n\ntest result: ok. 2 passed; 0 failed; 0 ignored; 0 measured; 0 filtered out; finished in 0.00s\n' ;;
esac
'''


class CargoEach(unittest.TestCase):
    def run_it(self, word, *args):
        with tempfile.TemporaryDirectory() as d:
            for x in ("src/pipeline/run", "tmp", "bin", "cache/cargo"):
                os.makedirs(f"{d}/{x}")
            for name in ("cargo.sh", "cargo-each.sh"):
                with open(f"{RUN}/{name}") as f, open(f"{d}/src/pipeline/run/{name}", "w") as g:
                    g.write(f.read())
                os.chmod(f"{d}/src/pipeline/run/{name}", 0o755)
            with open(f"{d}/bin/cargo", "w") as f:
                f.write(CARGO)
            os.chmod(f"{d}/bin/cargo", 0o755)
            env = {**os.environ, "PATH": f"{d}/bin:{os.environ['PATH']}", "TMPDIR": f"{d}/tmp", "PIPE_CACHE": f"{d}/cache", "PIPE_REPORT": f"{d}/report.json", "CALLS": f"{d}/calls"}
            r = subprocess.run(["pipeline/run/cargo-each.sh", word, "--locked", "--", *args], cwd=f"{d}/src", env=env, text=True, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
            with open(f"{d}/report.json") as f, open(f"{d}/calls") as g:
                return r.returncode, r.stdout, json.load(f), [x for x in g.read().splitlines() if not x.startswith("fetch")]

    def test_a_red_one_before_a_green_one(self):
        code, said, report, calls = self.run_it("test", "-p red", "-p green")
        self.assertEqual((code, calls), (1, ["test --locked -p red", "test --locked -p green"]))
        self.assertEqual(report["message"], "red: a::slow, b::other")
        self.assertEqual([f.get("test") for f in report["findings"]], ["a::slow", "b::other", None])
        self.assertEqual(report["findings"][-1]["message"], "cargo test --locked -p red")
        self.assertEqual(report["tests"], {"run": 5, "skipped": 1, "why": {"needs a game": 1}})
        self.assertIn("took 301 ms", said[said.rindex("test result: ok. 2 passed"):])   # the end of a log is what a person sees first

    def test_what_does_not_compile_is_red_without_a_test(self):
        code, _, report, calls = self.run_it("test", "-p broken", "-p green")
        self.assertEqual((code, len(calls), report["message"]), (1, 2, "red: cargo test --locked -p broken"))

    def test_green(self):
        code, _, report, _ = self.run_it("test", "-p green", "-p more")
        self.assertEqual((code, report), (0, {"findings": [], "tests": {"run": 4, "skipped": 0}}))

    def test_a_check_has_no_tests_to_count(self):
        code, _, report, _ = self.run_it("check", "-p broken")
        self.assertEqual((code, report["findings"]), (1, [{"message": "cargo check --locked -p broken"}]))
        self.assertNotIn("tests", report)


if __name__ == "__main__":
    unittest.main()
