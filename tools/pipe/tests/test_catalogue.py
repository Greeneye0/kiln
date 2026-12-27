# SPDX-License-Identifier: MIT
"""pipe check, pipe fix and the check that finds forgotten checks, on a made-up repository."""
import json
import os
import pathlib
import subprocess
import sys

from tests.made_up import GIT, PIPE, MadeUp, SmallBuild
import complete

CHECKS = '''
schema = 1

[check.says]
run = "run/says.sh 42"
why = "the program says 42"
deps = ["prog"]
tier = "full"

[check.unit]
discover = "tests/test_*.py"
run = "run/unit.sh {name}"
why = "the unit tests: {name}"
tier = "merge"

[check.table]
run = "run/table.sh --check"
fix = "run/table.sh"
fixes = ["gen/*.txt"]
src = ["src/value.txt", "gen/*.txt"]
why = "gen/ is what value.txt makes"
tier = "edit"

[check.slow]
run = "run/slow.sh"
src = ["src/value.txt"]
why = "a long one"
tier = "nightly"

[check.finished]
run = "run/slow.sh"
src = ["release:*"]
why = "the finished folder"
tier = "release"
'''
STEPS = '''
[input.release]
why = "a finished folder"

[step.header]
run = "run/header.sh"
why = "value.h"
kind = "build"
src = ["src/value.txt"]
out = ["value.h"]

[step.prog]
run = "run/prog.sh"
why = "the program"
kind = "build"
src = ["src/*.cpp", "src/*.h"]
deps = ["header"]
out = ["bin/*"]
'''
TABLE = '''
#!/bin/bash
set -e
to=$PIPE_OUT; [ "$1" = --check ] && to=$TMPDIR
mkdir -p "$to/gen"
for w in $(cat src/value.txt); do echo "made from $w" >"$to/gen/$w.txt"; done
if [ "$1" = --check ]; then diff -r "$to/gen" gen; fi
'''


class Checks(SmallBuild):
    def setUp(self):
        super().setUp()
        self.steps(STEPS)
        self.write("pipeline/checks/a.toml", CHECKS)
        self.write("run/unit.sh", '#!/bin/sh -e\nexec python3 -m unittest "tests.$1"\n')
        self.write("run/table.sh", TABLE)
        self.write("run/slow.sh", "#!/bin/sh\necho slow\n")
        self.write("gen/42.txt", "made from 42\n")
        self.commit("the main line")
        self.git("checkout", "-q", "-b", "work")

    def ran(self):
        return sorted(os.listdir(f"{self.runs}/{self.newest_run()}/steps"))

    def test_only_what_the_change_touches(self):
        for words in (["check"], ["check", "--plan"]):   # nothing to check is no pass
            self.assertRegex(self.pipe(*words, want=2).stdout, r"(?m)^NOTHING CHECKED: no file differs from [0-9a-f]{9} \(main\)")
        self.write("docs/notes.md", "nobody reads this either\n")
        r = self.pipe("check", want=2).stdout
        self.assertIn("NOTHING CHECKED: no check of the full check is touched by the 1 files changed since", r)
        self.assertIn("no check reads 1 of the changed files: docs/notes.md", r)
        self.assertFalse(os.path.exists(self.runs))
        self.write("tests/test_b.py", "import unittest\n\n\nclass B(unittest.TestCase):\n    def test_b(self):\n        self.assertEqual(1, 2)\n")
        r = self.pipe("check", want=1)  # nobody added the new file, and it is seen
        self.assertEqual(["unit~test_b"], self.ran())
        self.assertIn("1 != 2", self.pipe("log", "unit/test_b", want=0).stdout, r.stdout)
        os.unlink(f"{self.repo}/tests/test_b.py")
        self.write("src/word.h", '#define WORD "%d\\n" // the same\n')
        self.pipe("check", want=0)
        self.assertEqual(["header", "prog", "says"], self.ran())  # through what it depends on
        self.commit("on the branch")
        self.pipe("check", "--fresh", want=0)
        self.assertEqual(["header", "prog", "says"], self.ran())  # a commit of the branch counts like a change nobody committed

    def test_nightly_checks_are_named_and_not_run(self):
        self.write("src/value.txt", "42\n\n")
        r = self.pipe("check", want=0)
        self.assertNotIn("slow", self.ran())
        self.assertIn("only in the nightly tier: slow", r.stdout)

    def test_a_check_that_runs_only_when_it_is_touched(self):
        self.write("pipeline/checks/a.toml", CHECKS.replace('tier = "nightly"', 'tier = "touched"'))
        self.commit("the tier")
        self.git("branch", "-f", "main", "HEAD")
        self.write("src/value.txt", "42\n\n")
        self.pipe("check", want=0)
        self.assertIn("slow", self.ran())
        r = self.pipe("check", "--full", want=0).stdout
        self.assertNotIn("slow", self.ran())
        self.assertIn("not part of this: 1 checks of the tier touched (pipe check runs those that a change touches): slow", r)
        self.assertRegex(self.pipe("check", "--full", "--plan", want=0).stdout, r"only when a change touches them, and nightly\n +slow")
        self.pipe("check", "--tier", "nightly", want=0)
        self.assertIn("slow", self.ran())
        self.git("checkout", "-q", "--", "src/value.txt")
        self.write("docs/x.md", "nothing reads this\n")
        self.assertNotIn("slow  ", self.pipe("check", "--plan", want=2).stdout.split("only when a change")[0])

    def test_a_changed_entry_and_a_file_that_went(self):
        text = CHECKS.replace('why = "a long one"', 'why = "a long one"\nlimit_s = 9').replace('run/says.sh 42', 'run/says.sh  42 ')
        self.write("pipeline/checks/a.toml", text)
        r = self.pipe("check", "--plan", want=0).stdout
        self.assertRegex(r, r"says +full +1 .*its entry changed")
        self.assertRegex(r, r"slow +nightly +1 +TOUCHED by its entry changed")
        self.assertNotRegex(r, r"table .*TOUCHED|table .*because")
        self.write("pipeline/checks/a.toml", CHECKS)
        os.unlink(f"{self.repo}/gen/42.txt")
        self.write("gen/7.txt", "x\n")
        self.assertRegex(self.pipe("check", "--plan", want=0).stdout, r"table +edit +1 .*gen/42.txt is gone")

    def test_what_a_change_is_compared_with(self):
        self.write("src/value.txt", "42 \n")
        self.commit("one")
        self.assertIn("table", self.pipe("check", "--plan", want=0).stdout.split("of the full check, not run now")[0])
        r = self.pipe("check", "--plan", "--base", "HEAD", want=2).stdout
        self.assertIn("0 of 5 checks", r)
        self.assertIn("there is no commit 'nonsense'", self.pipe("check", "--base", "nonsense", want=4).stdout)
        self.git("branch", "-m", "main", "old")
        self.assertIn("neither origin/main nor main", self.pipe("check", want=4).stdout)

    def test_named_checks_and_tiers(self):
        self.pipe("check", "table", "unit", want=0)
        self.assertEqual(["table", "unit~test_a"], self.ran())
        self.pipe("check", "un*", want=0)
        self.assertEqual(["unit~test_a"], self.ran())
        self.assertIn("Did you mean table", self.pipe("check", "tabel", want=4).stdout)
        r = self.pipe("check", "--full", want=0).stdout
        self.assertIn("not part of this: 1 checks of the tier nightly: slow", r)   # as today's check says that it does not run the native suites
        self.assertEqual(["header", "prog", "says", "table", "unit~test_a"], self.ran())
        self.pipe("check", "--tier", "edit", want=0)
        self.assertEqual(["table"], self.ran())
        self.assertIn("leave out --full", self.pipe("check", "table", "--full", want=4).stdout)
        self.assertIn("--input release=DIR", self.pipe("check", "--release", want=4).stdout)
        os.makedirs(f"{self.home}/done")
        with open(f"{self.home}/done/a.zip", "w", encoding="ascii") as f:
            f.write("x")
        self.pipe("check", "--release", "--input", f"release={self.home}/done", want=0)
        self.assertEqual(["finished"], self.ran())

    def test_a_plan_for_a_door(self):
        self.write("pipeline/checks/a.toml", CHECKS.replace('why = "gen/ is', 'needs = ["no-such-program"]\nwhy = "gen/ is'))
        self.commit("a need")
        base = self.git("rev-parse", "HEAD")
        p = json.loads(self.pipe("check", "--full", "--plan", "--json", "--machines", "2", want=3).stdout)
        self.assertEqual(("check:full", [], ["1", "2"]), (p["target"], p["base"], list(p["seconds"])))
        self.assertEqual({"header": "build", "prog": "build", "says": "check", "table": "check", "unit/test_a": "check"}, {s["step"]: s["kind"] for s in p["steps"]})
        self.assertEqual({"table": ["no-such-program"]}, {s["step"]: s["needs"] for s in p["steps"] if s["needs"]})
        self.assertIn("not part of this: 1 checks of the tier nightly: slow", p["notes"])
        self.write("gen/42.txt", "made from 42\n\n")
        self.commit("one")
        p = json.loads(self.pipe("check", "--base", base, "--plan", "--json", want=3).stdout)
        self.assertEqual(("check:changed", [base], ["table"]), (p["target"], p["base"], [s["step"] for s in p["steps"]]))
        p = json.loads(self.pipe("check", "--base", "HEAD", "--plan", "--json", want=2).stdout)
        self.assertEqual([], p["steps"])
        self.assertIn("NOTHING CHECKED", p["notes"][0])
        self.assertFalse(os.path.exists(self.runs))
        for words in (["--json"], ["--machines", "2"], ["--plan", "--machines", "2"]):
            self.assertIn("--json goes with --plan, and --machines with both", self.pipe("check", *words, want=4).stdout)

    def test_two_commits_to_compare_with(self):
        first = self.git("rev-parse", "HEAD")
        self.write("gen/42.txt", "made from 42\n\n")
        self.commit("one")
        second = self.git("rev-parse", "HEAD")
        self.write("tests/test_a.py", pathlib.Path(self.repo, "tests/test_a.py").read_text() + "\n")
        self.commit("two")
        for words, want in (((second,), {"unit/test_a"}), ((second, first), {"unit/test_a", "table"})):
            p = json.loads(self.pipe("check", *(x for c in words for x in ("--base", c)), "--plan", "--json", want=0).stdout)
            self.assertEqual((list(words), want), (p["base"], {s["step"] for s in p["steps"]}))
        self.assertIn("there is no commit 'nonsense'", self.pipe("check", "--base", first, "--base", "nonsense", want=4).stdout)

    def test_a_nightly_check_whose_folder_nobody_gave(self):
        """The rest of the night runs, and it is named. A tier that a release asks for is whole or refused."""
        self.steps(STEPS + '[input.other]\nwhy = "another folder"\n')
        self.write("pipeline/checks/a.toml", CHECKS.replace('src = ["src/value.txt"]\nwhy = "a long one"', 'src = ["other:*"]\nwhy = "a long one"'))
        r = self.pipe("check", "--tier", "nightly", want=0).stdout
        self.assertNotIn("slow", self.ran())
        self.assertIn("table", self.ran())
        self.assertRegex(r, "(?m)^NOT CHECKED, without --input other=DIR: slow$")
        os.makedirs(f"{self.home}/other")
        with open(f"{self.home}/other/a", "w", encoding="ascii") as f:
            f.write("x")
        self.assertNotIn("NOT CHECKED", self.pipe("check", "--tier", "nightly", "--input", f"other={self.home}/other", want=0).stdout)
        self.assertIn("slow", self.ran())
        self.write("pipeline/checks/a.toml", pathlib.Path(self.repo, "pipeline/checks/a.toml").read_text().replace('tier = "nightly"', 'tier = "full"'))
        self.assertIn("add --input other=DIR", self.pipe("check", "--full", want=4).stdout)

    def test_the_plan_lists_every_check(self):
        r = self.pipe("check", "--full", "--plan", want=0).stdout
        for name in ("says", "unit", "table", "slow", "finished"):
            self.assertRegex(r, rf"(?m)^  {name} ")
        self.assertIn("3 of 5 checks", r)
        self.assertIn("header", r)
        self.assertFalse(os.path.exists(self.runs))

    def test_a_machine_that_cannot_is_no_red_check(self):
        self.write("pipeline/checks/a.toml", CHECKS.replace('why = "gen/ is', 'needs = ["no-such-program"]\nwhy = "gen/ is'))
        r = self.pipe("check", "table", want=3)
        self.assertIn("does not offer no-such-program", r.stdout)


MORE = '''
schema = 1

[check.beside]
discover = "data/*/suite.sh"
name = "path"
reads = "checks.toml"
run = "run/slow.sh {path}"
why = "reads what a list beside it names"
tier = "full"

[check.listed]
discover = "tests/test_*.py"
reads = ["tables/*.txt"]
run = "run/unit.sh {name}"
why = "reads what its table names"
tier = "full"

[check.pin]
run = "run/slow.sh"
src = ["sub.commit"]
why = "the submodule's commit"
tier = "full"

[check.linked]
run = "run/slow.sh"
deps = ["part"]
why = "every part that was found"
tier = "full"

[check.outside]
run = "run/slow.sh"
src = ["other:*", "tables/*.txt"]
why = "a folder that nobody gave"
tier = "full"

[check.finished]
run = "run/slow.sh"
src = ["release:*", "docs/release.md"]
why = "the finished folder"
tier = "release"

[check.night]
run = "run/slow.sh"
src = ["docs/night.md"]
why = "a long one"
tier = "nightly"
'''


class Touched(SmallBuild):
    """Every way a change can hide from the check that should see it. Only planned, not run: the plan says what would run and what not."""

    def setUp(self):
        super().setUp()
        self.steps(STEPS + '\n[input.other]\nwhy = "another folder"\n[step.part]\ndiscover = "parts/*.txt"\nrun = "run/slow.sh"\nwhy = "a part"\n'
                           'kind = "build"\nout = ["*"]\n')
        self.write("pipeline/checks/a.toml", MORE)
        self.write("run/unit.sh", '#!/bin/sh -e\nexec python3 -m unittest "tests.$1"\n')
        self.write("run/slow.sh", "#!/bin/sh\necho slow\n")
        self.write("data/one/suite.sh", "#!/bin/sh\n")
        self.write("data/one/checks.toml", 'schema = 1\nreads = ["data/shared/*.csv"]\n')
        for p in ("data/shared/a.csv", "data/shared/b.csv", "tables/a.txt", "tables/b.txt", "parts/a.txt", "parts/b.txt", "docs/release.md",
                  "docs/night.md", "tests/test_b.py", "crlf.txt"):
            self.write(p, "x\n")
        self.other = f"{self.home}/other"
        subprocess.run(["git", "init", "-q", self.other], check=True, env={**os.environ, **GIT})
        for text in ("one", "two"):
            subprocess.run(["git", "-C", self.other, "commit", "-q", "--allow-empty", "-m", text], check=True, env={**os.environ, **GIT})
        self.git("-c", "protocol.file.allow=always", "submodule", "--quiet", "add", self.other, "sub")
        self.commit("the main line")
        self.git("checkout", "-q", "-b", "work")

    def plan(self, *words, want=0, **env):
        """({entry: why it runs}, the other lines)"""
        out = self.pipe("check", "--plan", *words, want=want, **env).stdout.splitlines()
        runs = {}
        for line in out[2:] if out[1] == "runs" else []:
            if not line.startswith("  "):
                break
            if " because of " in line:
                runs[line.split()[0]] = line.partition(" because of ")[2]
        return runs, "\n".join(out)

    def gone(self, path):
        os.unlink(f"{self.repo}/{path}")

    def test_a_file_that_went_from_a_list_beside_the_check(self):
        self.gone("data/shared/a.csv")
        self.assertEqual({"beside": "data/shared/a.csv is gone"}, self.plan()[0])

    def test_a_file_that_went_from_the_reads_of_a_table(self):
        self.gone("tables/b.txt")
        runs, text = self.plan()
        self.assertEqual({"listed": "tables/b.txt is gone"}, runs)
        self.assertIn("touched too, but not run, without --input other=DIR: outside", text)

    def test_a_renamed_file(self):
        self.git("mv", "data/shared/a.csv", "data/shared/z.csv")
        self.assertEqual({"beside": "data/shared/a.csv is gone"}, self.plan()[0])
        self.git("mv", "data/shared/z.csv", "data/a.csv")   # now out of every pattern
        runs, text = self.plan()
        self.assertEqual({"beside": "data/shared/a.csv is gone"}, runs)
        self.assertIn("no check reads 1 of the changed files: data/a.csv", text)

    def test_the_commit_of_a_submodule(self):
        subprocess.run(["git", "-C", f"{self.repo}/sub", "checkout", "-q", "HEAD~1"], check=True, env={**os.environ, **GIT})
        runs, text = self.plan()
        self.assertEqual({"pin": "sub.commit"}, runs)

    def test_a_part_of_what_a_check_depends_on_went(self):
        self.gone("parts/a.txt")
        self.assertEqual({"linked": "part/a is gone"}, self.plan()[0])
        self.write("parts/a.txt", "x\n")
        self.write("parts/c.txt", "x\n")
        self.assertEqual({"linked": "part/c is new"}, self.plan()[0])

    def test_a_check_that_went(self):
        self.gone("tests/test_b.py")
        self.assertIn("checks that are gone since", self.plan(want=2)[1])
        self.assertIn(": listed/test_b", self.plan(want=2)[1])
        self.write("tests/test_b.py", "x\n")
        self.write("pipeline/checks/a.toml", MORE.replace("[check.night]", "[check.evening]"))
        text = self.plan(want=2)[1]
        self.assertRegex(text, r"checks that are gone since [^:]*: night(?m:$)")
        self.assertIn("only in the nightly tier: evening", text)

    def test_what_runs_only_elsewhere_is_named_and_is_no_pass(self):
        self.write("docs/night.md", "y\n")
        self.write("docs/release.md", "y\n")
        text = self.plan(want=2)[1]
        for line in ("NOTHING CHECKED: no check of the full check is touched by the 2 files", "touched too, but not run, only in the nightly tier: night",
                     "touched too, but not run, only on a finished release: finished"):
            self.assertIn(line, text)
        self.assertNotIn("no check reads", text)

    def test_files_that_nobody_reads(self):
        self.write("Makefile", "all:\n")   # the root
        self.write("new/folder/tool.py", "x\n")   # never added to git
        self.write("tables/a.txt", "y\n")
        runs, text = self.plan()
        self.assertEqual({"listed": "tables/a.txt"}, runs)
        self.assertIn("no check reads 2 of the changed files: Makefile, new/folder/tool.py", text)

    def test_the_script_of_a_check_and_a_mode(self):
        self.write("run/unit.sh", "#!/bin/sh\n")
        self.assertEqual({"listed": "run/unit.sh"}, self.plan()[0])
        self.git("checkout", "-q", "run/unit.sh")
        self.write("data/shared/a.csv", "x\n", mode=0o755)
        self.assertEqual({"beside": "data/shared/a.csv"}, self.plan()[0])

    def test_what_gitattributes_makes_of_a_file(self):
        self.write(".gitattributes", "tables/a.txt text eol=crlf\n")   # the blob is the same, the bytes a step sees are not
        self.assertEqual({"listed": "tables/a.txt"}, self.plan()[0])

    def test_the_build_image(self):
        self.write("pipeline/image/built.toml", 'contents = "x"\n')
        self.assertEqual({"linked": "part/a: the build image changed"}, self.plan(PIPE_SEAL="auto")[0])

    def test_main_was_merged_and_a_file_of_it_undone(self):
        """Both lines merged each other: there are two commits where they left each other, and against one of them nothing differs."""
        self.write("tables/a.txt", "of the branch\n")
        self.commit("branch")
        branch = self.git("rev-parse", "HEAD")
        self.git("checkout", "-q", "main")
        self.write("data/shared/a.csv", "of main\n")
        self.commit("main")
        main = self.git("rev-parse", "HEAD")
        self.git("merge", "-q", "--no-edit", branch)
        self.git("checkout", "-q", "work")
        self.git("merge", "-q", "--no-edit", main)
        self.git("checkout", "-q", branch, "--", "data/shared/a.csv")
        self.commit("what main did to this file is undone")
        self.assertEqual({"beside", "listed"}, set(self.plan()[0]))

    def test_a_merge_of_main_is_no_change_of_the_branch(self):
        self.write("tables/a.txt", "y\n")
        self.commit("branch")
        self.git("checkout", "-q", "main")
        self.write("data/shared/a.csv", "of main\n")
        self.commit("main")
        self.git("checkout", "-q", "work")
        self.assertEqual({"listed"}, set(self.plan("--base", "main")[0]))   # main went on, so it is not an ancestor: what counts is where they parted
        self.git("merge", "-q", "--no-edit", "main")
        self.assertEqual({"listed"}, set(self.plan()[0]))

    def test_a_base_whose_step_files_this_pipe_cannot_read(self):
        self.write("pipeline/steps.toml", "schema = 99\n")
        self.commit("of another time")
        self.git("checkout", "-q", "HEAD~1", "--", "pipeline/steps.toml")
        runs, text = self.plan("--base", "HEAD")
        self.assertEqual({"beside", "listed", "pin", "linked"}, set(runs))   # all of it counts as new
        self.assertEqual({"a new entry"}, set(runs.values()))


class Fix(Checks):
    def setUp(self):
        super().setUp()
        self.write("src/value.txt", "42 43\n")
        self.write("gen/old.txt", "from a value that is gone\n")
        self.write("gen/42.txt", "somebody typed here\n")

    test_only_what_the_change_touches = test_nightly_checks_are_named_and_not_run = test_a_changed_entry_and_a_file_that_went = test_a_check_that_runs_only_when_it_is_touched = None
    test_what_a_change_is_compared_with = test_named_checks_and_tiers = test_the_plan_lists_every_check = None
    test_a_machine_that_cannot_is_no_red_check = test_a_plan_for_a_door = test_two_commits_to_compare_with = test_a_nightly_check_whose_folder_nobody_gave = None

    def folder(self):
        return {p.name: p.read_text("ascii") for p in sorted(pathlib.Path(self.repo, "gen").iterdir())}

    def test_fix_writes_the_files_and_the_check_is_green(self):
        self.assertIn("fix: pipe fix table", self.pipe("check", "table", want=1).stdout)
        r = self.pipe("fix", "table", want=0).stdout
        self.assertRegex(r, r"(?s)changed +gen/42.txt.*new +gen/43.txt.*removed +gen/old.txt")
        self.assertEqual({"42.txt": "made from 42\n", "43.txt": "made from 43\n"}, self.folder())
        self.pipe("check", "table", want=0)
        self.assertIn("as they should be", self.pipe("fix", "table", want=0).stdout)

    def test_fix_needs_no_build_image(self):
        self.pipe("fix", "table", want=0, PIPE_SEAL="auto")
        self.assertEqual({"42.txt": "made from 42\n", "43.txt": "made from 43\n"}, self.folder())
        self.assertEqual("none", self.result("table.fix")["seal"])

    def test_a_patch_leaves_the_working_tree_alone(self):
        before, status = self.folder(), self.git("status", "--porcelain")
        self.pipe("fix", "table", "--patch", f"{self.home}/table.patch", want=0)
        self.assertEqual((before, status), (self.folder(), self.git("status", "--porcelain")))
        self.git("apply", f"{self.home}/table.patch")
        self.assertEqual({"42.txt": "made from 42\n", "43.txt": "made from 43\n"}, self.folder())

    def test_changes_nobody_committed_are_named_and_kept(self):
        self.commit("all of it")
        self.write("gen/42.txt", "typed since\n")
        self.write("gen/mine.txt", "a new file of mine\n")
        r = self.pipe("fix", "table", "--patch", f"{self.home}/table.patch", want=0).stdout
        self.assertRegex(r, r"changed +gen/42.txt  \(it held changes that are not committed\)")
        self.assertNotIn("what those files held", r)
        r = self.pipe("fix", "table", want=0).stdout
        self.assertRegex(r, r"changed +gen/42.txt  \(it held changes that are not committed\)")
        self.assertRegex(r, r"removed +gen/mine.txt  \(it held changes that are not committed\)")
        self.assertRegex(r, r"(?m)removed +gen/old.txt$")   # that one is in git
        before = pathlib.Path(r.split("what those files held before is in ")[1].split("\n")[0])
        self.assertEqual({"42.txt": "typed since\n", "mine.txt": "a new file of mine\n"}, {p.name: p.read_text() for p in (before / "gen").iterdir()})

    def test_nothing_is_written_if_one_file_is_not_what_it_was(self):
        gen = pathlib.Path(self.repo, "gen")
        table = pathlib.Path(self.repo, "run/table.sh").read_text()

        def refused(needle, during="", before=None):
            """`during` runs in the working tree while the fixer works."""
            self.write("run/table.sh", table + f"cd '{self.repo}'; {during}\n" if during else table)
            if before:
                before()
            r = self.pipe("fix", "table", "--fresh", want=4).stdout
            self.assertIn(needle, r)
            self.assertIn("Nothing was written", r)

        refused("gen/42.txt was changed while pipe worked", "echo later >gen/42.txt")
        self.assertEqual({"42.txt": "later\n", "old.txt": "from a value that is gone\n"}, self.folder())
        refused("gen/old.txt was changed while pipe worked", "echo later >gen/old.txt")
        refused("gen/43.txt is there, but git ignores it or it is newer", "echo mine >gen/43.txt")
        self.assertEqual({"42.txt": "later\n", "43.txt": "mine\n", "old.txt": "later\n"}, self.folder())
        (gen / "43.txt").unlink()
        refused("gen/42.txt is gone since pipe started", "rm gen/42.txt")
        self.write("gen/42.txt", "back\n")
        away = pathlib.Path(self.home, "away")
        refused("leads through a link to another folder", f"mv gen '{away}'; ln -s '{away}' gen")
        self.assertEqual({"42.txt": "back\n", "old.txt": "later\n"}, {p.name: p.read_text() for p in away.iterdir()})

    def test_a_link_is_no_generated_file(self):
        self.write("run/table.sh", "#!/bin/sh\nmkdir -p $PIPE_OUT/gen; echo x >$PIPE_OUT/gen/a.txt; ln -s a.txt $PIPE_OUT/gen/b.txt\n")
        before = self.folder()
        self.assertIn("made a link, gen/b.txt", self.pipe("fix", "table", want=4).stdout)
        self.assertEqual(before, self.folder())

    def test_what_cannot_be_made(self):
        self.assertIn("unit/test_a has no generated files", self.pipe("fix", "unit", want=4).stdout)
        self.write("run/table.sh", "#!/bin/sh\necho no; exit 1\n")
        before = self.folder()
        r = self.pipe("fix", "table", want=1).stdout
        self.assertIn("again: pipe fix table", r)
        self.assertEqual(before, self.folder())


class Forgotten(MadeUp):
    """complete.py: every kind of file it must notice, and every line of not-a-check.toml that no longer holds."""

    def setUp(self):
        super().setUp()
        self.steps("")
        self.write("run/unit.sh", "#!/bin/sh\n")
        self.write("pipeline/checks/a.toml", 'schema = 1\n[check.unit]\ndiscover = "a/test_*.py"\nrun = "run/unit.sh"\nwhy = "w"\n'
                                             'tier = "full"\nclass = "pure"\nowner = "o"\nprotects = "p"\ncovers = ["b/gen.py"]\n')
        self.write("a/test_one.py", "")
        self.write("b/gen.py", 'ap.add_argument("--check")\n')

    def found(self):
        return [f"{p}: {t}" for p, t in complete.findings(self.repo)[0]]

    def excuse(self, text):
        self.write("pipeline/checks/not-a-check.toml", "schema = 1\n[files]\n" + text)

    def test_everything_has_a_place(self):
        self.assertEqual([], self.found())
        r = subprocess.run([sys.executable, f"{PIPE}/complete.py", self.repo], capture_output=True, text=True, env={**os.environ, **GIT})
        self.assertEqual((0, "2 files look like a check; 2 belong to an entry, 0 have a reason not to; 0 findings\n"), (r.returncode, r.stdout))

    def test_a_test_that_python_never_comes_to(self):
        start, one = 'if __name__ == "__main__":\n    unittest.main()\n', "class A(unittest.TestCase):\n    def test_a(self):\n        pass\n"
        for text, name in ((f"{one}\n\n{start}", None), (f"{one}\n\n{start}\n\nDONE = 1\n", None), (f"{start}\n\n{one}", "A"),
                           (f"{one}\n\n{start}\n    def test_b(self):\n        pass\n", "test_b"), (f"{one}\n\n{start}\n\n{one.replace('A(', 'B(')}", "B")):
            with self.subTest(text):
                self.write("a/test_one.py", text)
                self.assertEqual([f"a/test_one.py: {name} stands below the line that starts the tests, so it never runs: move that line to the end of the file"]
                                 if name else [], self.found())

    def test_a_new_file_without_an_entry(self):
        for path, text in (("c/test_new.py", ""), ("c/new_test.py", ""), ("native/x/tests/new_test.sh", ""), ("native/x/test-new.sh", ""), ("native/x/test-new.py", ""), ("c/new-test.mjs", ""),
                           ("launcher/tests/new.spec.ts", ""), ("c/New.Tests.csproj", ""), ("crates/a/tests/new.rs", ""), ("schema/tests/new.mjs", ""),
                           ("c/tool.py", 'p.add_argument("--check", action="store_true")\n'), ("c/tool.sh", "case $1 in\n  --check) c=1 ;;\nesac\n"),
                           ("c/tool.ts", 'if (process.argv.includes("--check")) {}\n')):
            with self.subTest(path):
                self.write(path, text, mode=0o644)
                got = self.found()
                self.assertEqual(1, len(got), got)
                self.assertRegex(got[0], rf"^{path}: (looks like a test|is a tool with --check) and no entry runs it")
                os.unlink(f"{self.repo}/{path}")
        self.write("c/caller.py", 'subprocess.run(["tool.py", "--check"])\n')  # only calls one
        self.write("native/third_party/x/tests/a_test.sh", "")
        self.assertEqual([], self.found())

    def test_a_script_in_a_test_folder_that_nothing_starts(self):
        self.write("x/tests/prove.sh", "#!/bin/sh\n")
        self.write("x/tests/deep/lab.py", 'if __name__ == "__main__":\n    main()\n')
        self.write("x/tests/module.py", "VALUE = 1\n")   # others import it
        self.assertEqual(["x/tests/deep/lab.py: is a script in a test folder", "x/tests/prove.sh: is a script in a test folder"],
                         sorted(x.partition(" and no entry")[0] for x in self.found()))
        self.excuse('"x/tests/prove.sh" = "needs a running game, a person starts it"\n')
        self.write("x/tests/prove.sh", "#!/bin/sh\npython3 deep/lab.py\n")   # what a file with a reason uses is a part of it
        self.assertEqual([], self.found())
        self.write("x/tests/prove.sh", "#!/bin/sh\n# python3 deep/lab.py\n")
        self.assertEqual(1, len(self.found()))
        self.write("a/test_one.py", 'run("lab.py")\n')   # and so is what a test uses
        self.assertEqual([], self.found())
        self.write("a/test_one.py", "")
        self.write("crates/a/tests/new.rs", '    Command::new("python3").arg("lab.py");\n')
        self.assertEqual(["crates/a/tests/new.rs"], [x.split(":")[0] for x in self.found()])   # it needs an entry, its helper does not

    def test_a_script_of_an_entry_brings_what_it_calls(self):
        self.write("a/test_one.py", 'run("a/deep/helper_test.py")\nrun("only_once_test.sh")\nrun("test_twice.py")\n')
        for p in ("a/deep/helper_test.py", "far/only_once_test.sh", "far/test_twice.py", "a/deep/test_twice.py"):
            self.write(p, "")
        self.assertEqual(["far/test_twice.py"], [x.split(":")[0] for x in self.found()])  # a name that is there twice means the one below it

    def test_a_comment_brings_nothing(self):
        self.write("c/test_new.py", "")
        for text in ('#!/usr/bin/env python3\n"""test_new.py checks the same.\n"""\n', "# as test_new.py\n", "  // test_new.py\n"):
            self.write("a/test_one.py", text)
            self.assertEqual(["c/test_new.py"], [x.split(":")[0] for x in self.found()])
        self.write("a/test_one.py", '"""x"""\nrun("test_new.py")  # and it runs\n')
        self.assertEqual([], self.found())

    def test_reasons(self):
        self.write("c/test_new.py", "")
        self.excuse('"c/*.py" = "needs a running game, a person starts it"\n')
        self.assertEqual([], self.found())
        self.excuse('"c/*.py" = "later"\n')
        self.assertIn("needs a reason", self.found()[0])
        self.excuse('"c/*.py" = "needs a running game, a person starts it"\n"d/*.py" = "a folder that went away"\n"a/*.py" = "somebody forgot this line"\n')
        got = self.found()
        self.assertEqual(2, len(got), got)
        self.assertIn("'d/*.py' matches no file", got[0])
        self.assertIn("'a/*.py' belongs to unit", got[1])

    def test_a_reason_counts_more_than_a_name_in_a_message(self):
        self.write("a/test_one.py", 'skip("far/build_test.sh builds the tool")\n')
        self.write("far/build_test.sh", 'run("inner_test.py")\n')
        self.write("far/inner_test.py", "")
        self.excuse('"far/build_test.sh" = "needs a compiler that no machine has"\n')
        self.assertEqual(["far/inner_test.py"], [x.split(":")[0] for x in self.found()])  # nor does it bring what the script would run

    def test_an_entry_says_who_and_when(self):
        self.write("pipeline/checks/b.toml", 'schema = 1\n[check.other]\nrun = "run/unit.sh"\nwhy = "w"\ntier = "full"\ncovers = ["gone/*.py"]\n')
        got = self.found()
        self.assertIn("[check.other] does not say its class, owner, protects", got[0])
        self.assertIn("covers 'gone/*.py', and no such file is there", got[1])
