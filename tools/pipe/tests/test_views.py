# SPDX-License-Identifier: MIT
"""views.py: a rule script that sees less in pipe than in the repository, and is green about it."""
import os
import subprocess
import sys

from tests.made_up import GIT, PIPE, MadeUp
import views

ENTRY = 'schema = 1\n[check.rule]\nrun = "pipeline/run/rule.py --find x tools/rule.py --strict"\nsrc = [%s]\nwhy = "w"\n'


class Views(MadeUp):
    def setUp(self):
        super().setUp()
        self.steps("")
        self.write("pipeline/run/rule.py", "#!/usr/bin/env python3\n", mode=0o755)
        self.write("a/one.txt", "1")
        self.write("a/two.txt", "2")
        self.write("other/case.txt", "3")
        self.entry('"a/*.txt"')
        self.rule("for p in sorted(glob.glob('a/*.txt')): open(p).read()")

    def entry(self, src):
        self.write("pipeline/checks/a.toml", ENTRY % src)

    def rule(self, text):
        self.write("tools/rule.py", f"import glob, multiprocessing, os, sys\nassert sys.argv[1:] == ['--strict']\n{text}\n")

    def found(self):
        return [f"{p}: {t}" for p, t in views.findings(self.repo)[0]]

    def test_a_rule_that_opens_what_its_entry_names(self):
        self.assertEqual([], self.found())
        r = subprocess.run([sys.executable, f"{PIPE}/views.py", self.repo], capture_output=True, text=True, env={**os.environ, **GIT})
        self.assertEqual((0, "1 rule scripts, each run with the whole repository; 0 findings\n"), (r.returncode, r.stdout))

    def test_a_pattern_that_finds_less_in_pipe(self):
        self.entry('"a/*.txt", "!a/two.txt"')
        self.assertRegex(self.found()[0], r"^a/two.txt: tools/rule.py opens this, and src of \[check.rule\] does not name it")

    def test_a_rule_that_skips_itself_without_its_file(self):
        self.rule("if os.path.exists('other/case.txt'): open('other/case.txt')\nopen('a/one.txt')")
        self.assertRegex(self.found()[0], r"^other/case.txt: ")
        self.entry('"a/*.txt", "other/case.txt"')
        self.assertEqual([], self.found())

    def test_a_file_that_a_forked_process_opens(self):
        self.rule("def one(p):\n    open(p).read()\nwith multiprocessing.get_context('fork').Pool(2) as pool:\n    pool.map(one, ['a/one.txt', 'other/case.txt'])")
        self.assertRegex(self.found()[0], r"^other/case.txt: ")

    def test_its_own_verdict_does_not_matter_but_a_crash_does(self):
        self.rule("open('a/one.txt')\nsys.exit(1)")
        self.assertEqual([], self.found())
        self.rule("open('a/one.txt')\nopen('b/gone.txt')")
        self.assertRegex(self.found()[0], r"^tools/rule.py: \[check.rule\] could not run here: FileNotFoundError")

    def test_it_does_not_run_itself(self):
        self.assertTrue(os.path.samefile(f"{PIPE}/../../{views.SELF}", views.__file__))
        self.write("pipeline/checks/a.toml", f'schema = 1\n[check.rule-views]\nrun = "pipeline/run/rule.py {views.SELF} ."\nwhy = "w"\n')
        self.assertEqual(([], 0), views.findings(self.repo))

    def test_no_rule_at_all_is_no_pass(self):
        self.write("pipeline/checks/a.toml", "schema = 1\n")
        r = subprocess.run([sys.executable, f"{PIPE}/views.py", self.repo], capture_output=True, text=True, env={**os.environ, **GIT})
        self.assertEqual(2, r.returncode)
