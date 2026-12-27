# SPDX-License-Identifier: MIT
"""A made-up build run as a person runs it, and what the commands say about it."""
import json
import os
import unittest

from tests.made_up import STEPS, SmallBuild, events


class ASmallBuild(SmallBuild):
    def verdicts(self):
        return {e["step"]: e["verdict"] for e in events(self) if e["ev"] == "end"}

    def ran(self):
        return {e["step"] for e in events(self) if e["ev"] == "start"}

    def test_green_and_what_the_second_run_takes(self):
        r = self.pipe("run", "all", "--here", want=0)
        self.assertEqual({"header": "PASS", "prog": "PASS", "says": "PASS", "unit": "PASS"}, self.verdicts())
        self.assertIn("GREEN  4 of 4   all @", r.stdout)
        self.assertIn("PASS  the unit tests\nPASS  the program says 42", r.stdout)
        first = self.newest_run()
        self.pipe("run", "all", want=0)
        self.assertNotEqual(first, self.newest_run())
        self.assertEqual({"says", "unit"}, self.ran(), "builds come from the store, checks always run")
        self.assertEqual("box", self.result("prog")["reused_from"]["machine"])
        self.assertEqual(self.result("prog", first)["digest"], self.result("prog")["digest"])
        self.pipe("run", "all", "--fresh", want=0)
        self.assertEqual({"header", "prog", "says", "unit"}, self.ran())
        self.assertEqual("it says 42", self.pipe("log", "says", want=0).stdout.strip())

    def test_a_changed_input(self):
        self.pipe("run", "all", want=0)
        self.write("docs/notes.md", "still nobody\n")
        self.assertRegex(self.pipe("plan", "all", want=0).stdout, "take  prog ")
        self.write("src/word.h", '#define WORD "%d\\n\\n"\n')
        out = self.pipe("plan", "all", want=0).stdout
        self.assertRegex(out, "take  header ")
        self.assertRegex(out, r"run   prog .* file src/word\.h: changed")
        self.assertIn("with changes", out)
        self.assertRegex(self.pipe("why", "prog", want=0).stdout, r"no result for this key yet\nagainst .*\n  file src/word.h: changed\n$")
        self.pipe("run", "all", want=0)
        self.assertEqual({"prog", "says", "unit"}, self.ran())
        # with a run named, it is the run's key against the one before it
        self.assertRegex(self.pipe("why", "prog", self.newest_run(), want=0).stdout, "file src/word.h: changed")

    def test_the_same_output_stops_the_wave(self):
        self.pipe("run", "all", want=0)
        self.write("run/header.sh", '#!/bin/sh -e\n# says the same\necho "#define VALUE $(cat src/value.txt)" >"$PIPE_OUT/value.h"\n')
        self.pipe("run", "all", want=0)
        self.assertEqual({"header", "says", "unit"}, self.ran())

    def test_a_red_test(self):
        self.write("src/value.txt", "41\n")
        r = self.pipe("run", "all", want=1)
        self.assertEqual("FAIL", self.verdicts()["says"])
        self.assertEqual("PASS", self.verdicts()["unit"])
        self.assertIn("RED  1 of 4   all @", r.stdout)
        self.assertIn("FAIL  the program says 42 (see pipe log says)", r.stdout)
        res = self.result("says")
        self.assertEqual((1, 1, "whole"), (res["exit"], len(res["tries"]), [e["view"] for e in events(self) if e["ev"] == "start" and e["step"] == "says"][1]))
        self.assertIn("it says 41", self.pipe("log", "says", want=0).stdout)

    def test_a_compile_error_leaves_what_waits_for_it(self):
        self.write("src/main.cpp", "int main() { return x; }\n")
        r = self.pipe("run", "all", want=1)
        self.assertEqual({"header": "PASS", "prog": "FAIL", "unit": "PASS"}, self.verdicts())
        self.assertIn("NOT RUN  the program says 42", r.stdout)
        self.assertIn("not run: says (because of prog)", r.stdout)

    def test_a_new_file_that_git_does_not_know_yet(self):
        self.pipe("run", "all", want=0)
        self.write("tests/test_b.py", "import unittest\n\n\nclass B(unittest.TestCase):\n    def test_b(self):\n        self.fail('found')\n")
        self.pipe("run", "all", want=1)
        self.assertEqual("FAIL", self.verdicts()["unit"])
        self.assertTrue(self.result("unit")["dirty"])
        self.assertEqual("?? tests/test_b.py", self.git("status", "--porcelain"))

    def test_plan_changes_nothing(self):
        def everything():
            return sorted((os.path.join(b, n), os.stat(os.path.join(b, n)).st_mtime_ns, os.stat(os.path.join(b, n)).st_mode)
                          for top in (self.store, self.runs, f"{self.repo}/src") for b, _, f in os.walk(top) for n in f)
        out = self.pipe("plan", "all", want=0).stdout
        self.assertEqual([], [x for x in everything() if not x[0].startswith(self.repo)])
        self.assertIn("4 to run, 0 from the store", out)
        self.assertRegex(out, r"run   prog +10s\?  after header")
        self.pipe("run", "all", want=0)
        before = everything()
        self.pipe("plan", "all", want=0)
        self.pipe("why", "prog", want=0)
        self.pipe("status", want=0)
        self.assertEqual(before, everything())

    def test_every_path_belongs_to_a_step(self):
        self.steps(STEPS, settings="")
        r = self.pipe("plan", "all", want=4)
        self.assertIn("no step's src names docs/notes.md: add it to the step that reads it, or to [unused]", r.stdout)
        self.pipe("run", "all", want=4)
        self.assertFalse(os.path.exists(self.runs))
        self.steps(STEPS + '\n[unused]\n"docs/**" = "for people"\n', settings="")
        self.pipe("plan", "all", want=0)
        self.write("src/new.rs", "fn x() {}\n")
        self.assertIn("names src/new.rs:", self.pipe("plan", "all", want=4).stdout)
        self.steps(STEPS)
        self.assertIn("is off ([settings] unnamed_paths): 2 paths belong to none", self.pipe("plan", "all", want=0).stdout)

    def test_the_commit_of_a_submodule_is_a_file(self):
        pins = "ab" * 20, "cd" * 20
        self.one('[ "$(cat third/part.commit)" = %s ]' % pins[0], 'src = ["third/part.commit"]')
        os.makedirs(f"{self.repo}/third/part")
        for pin, code in zip(pins, (0, 1)):  # the submodule is not checked out, and needs not be
            self.git("add", "-A")
            self.git("update-index", "--add", "--cacheinfo", f"160000,{pin},third/part")
            self.git("commit", "-q", "-m", "pin")
            self.pipe("run", "x", want=code)
        self.assertEqual("FAIL", self.result("x")["verdict"])

    def test_only(self):
        self.pipe("run", "all", "--only", "says", want=0)
        self.assertEqual({"header", "prog", "says"}, set(self.verdicts()))
        self.assertIn("unit is not part of says", self.pipe("run", "says", "--only", "unit", want=4).stdout)

    def test_a_step_sees_only_what_it_declares(self):
        self.one('env | cut -d= -f1 | sort >"$PIPE_OUT/env"; find . -type f | sort >"$PIPE_OUT/files"; ls "$PIPE_DEP" >"$PIPE_OUT/deps"\n'
                 'touch new 2>/dev/null && exit 1; ls -A "$HOME" "$TMPDIR" >"$PIPE_OUT/empty"; ls "$PIPE_CACHE" >"$PIPE_OUT/caches"',
                 'src = ["src/value.txt"]\ndeps = ["header"]\nout = ["*"]\nenv = ["SOME", "UNSET"]\ncache = ["cc"]\ncores = 3')
        self.pipe("run", "x", want=0, SOME="1", OTHER="2")
        got = {}
        for o in self.result("x")["outputs"]:
            with open(f"{self.store}/blob/{o['sha256'][:2]}/{o['sha256']}", encoding="utf-8") as f:
                got[o["path"]] = f.read().split()
        self.assertEqual({"CARGO_BUILD_JOBS", "CMAKE_BUILD_PARALLEL_LEVEL", "HOME", "LANG", "PATH", "PIPE_ALL_CORES", "PIPE_CACHE", "PIPE_CORES", "PIPE_DEP", "PIPE_IN",
                          "PIPE_MARK", "PIPE_OUT", "PIPE_OUT_PATTERNS", "PIPE_RAM_GB", "PIPE_REPORT", "PIPE_SRC", "PIPE_STEP", "SOME", "TMPDIR", "TZ"},
                         set(got["env"]) - {"PWD", "SHLVL", "_", "OLDPWD"})
        self.assertEqual(["./run/x.sh", "./src/value.txt"], got["files"])
        self.assertEqual((["header"], ["cc"]), (got["deps"], got["caches"]))

    def test_a_steps_folder_has_no_character_that_a_shell_quotes(self):
        for name in ("a", "b"):
            self.write(f"tests/{name}.txt", name)
        self.one('echo "$PIPE_STEP in $TMPDIR"; [ "$(printf %q "$TMPDIR")" = "$TMPDIR" ]', 'discover = ["tests/*.txt"]')
        self.pipe("run", "x", want=0)
        self.assertEqual({"x/a", "x/b"}, set(self.verdicts()))

    def alike(self, *scripts, more=""):
        """Checks a, b, … that see the same files, one after another."""
        for name, script in zip("abcd", scripts):
            self.write(f"run/{name}.sh", f"#!/bin/bash\n{script}\n")
        self.steps(STEPS + "".join(f'\n[step.{n}]\nrun = "run/{n}.sh"\nwhy = "{n}"\nkind = "check"\nsrc = ["run/*", "src/**"]\n{more}' for n, _ in zip("abcd", scripts)) +
                   f'\n[target.alike]\nwhy = "t"\nsteps = {json.dumps(list("abcd"[:len(scripts)]))}\n')

    def test_checks_with_the_same_files_share_a_folder(self):
        say = 'pwd; [ "$PWD" = "$PIPE_SRC" ] || exit; ! touch src/new 2>/dev/null || exit; stat -c %h src/value.txt; ls -d src/main.cpp'
        self.alike(say, say, say)
        self.pipe("run", "alike", "--cores", "1", want=0)
        said = {self.pipe("log", n, want=0).stdout for n in "abc"}
        self.assertEqual(1, len(said), said)
        self.assertRegex(said.pop(), r"/views/1\n\d+\nsrc/main.cpp\n$")
        self.assertFalse(os.path.exists(f"{self.runs}/{self.newest_run()}/views"), "it is gone with the run")
        self.write("run/c.sh", "#!/bin/sh\npwd\n")
        self.steps(STEPS + '\n[step.c]\nrun = "run/c.sh"\nwhy = "c"\nkind = "check"\nsrc = ["src/**"]\n')
        self.pipe("run", "c", want=0)
        self.assertRegex(self.pipe("log", "c", want=0).stdout, r"/work/c.1/view/src\n$", "alone it has its own")

    def test_a_check_that_leaves_something_in_the_shared_folder(self):
        for spoil, what in (("chmod u+w src; echo 1 >src/more.txt", "views/1/src"), ("chmod u+w src; rm src/word.h", "views/1/src"),
                            ("chmod u+w . src src/value.txt; echo 43 >src/value.txt", "views/1/src/value.txt")):
            with self.subTest(spoil):
                self.alike(spoil, "sleep 0.1")
                r = self.pipe("run", "alike", "--cores", "1", want=4)
                self.assertRegex(r.stdout, rf"wrote into an input \({what}[/a-z.]*\)")

    def test_one_that_writes_there_and_is_ended_by_its_limit(self):
        self.alike("chmod u+w src src/value.txt; echo 43 >src/value.txt; touch written; sleep 30", 'until [ "$(cat src/value.txt)" = 43 ]; do sleep 0.05; done', "true",
                   more="limit_s = 2\n")
        r = self.pipe("run", "alike", "--cores", "2", "--keep-going", want=4)
        self.assertRegex(r.stdout, r"BROKEN  a  .*wrote into an input \(views/1/src/value.txt\)")
        self.assertNotIn("PASS", {self.verdicts().get(n) for n in "bc"}, "what ran beside it, and after it, proves nothing")
        self.alike("true", "cat src/value.txt", "true")
        self.pipe("run", "alike", want=0)
        self.assertEqual("42\n", self.pipe("log", "b", want=0).stdout, "the next run has the files as they are")

    def test_one_that_writes_beside_a_check_with_other_files(self):
        self.write("run/c.sh", "#!/bin/bash\nsleep 0.6\ncat src/value.txt\n")
        self.alike("sleep 0.2; chmod u+w src src/value.txt; echo 43 >src/value.txt", "true")
        with open(f"{self.repo}/pipeline/steps.toml", encoding="utf-8") as f:
            text = f.read()
        self.write("pipeline/steps.toml", text.replace('steps = ["a", "b"]', 'steps = ["a", "b", "c"]') +
                   '\n[step.c]\nrun = "run/c.sh"\nwhy = "c"\nkind = "check"\nsrc = ["run/c.sh", "src/value.txt"]\nram_gb = 0.25\nlimit_s = 50\n')
        self.pipe("run", "alike", "--cores", "4", "--keep-going", want=4)
        self.assertEqual("BROKEN", self.verdicts()["a"])
        if self.verdicts()["c"] == "PASS":
            self.assertEqual("42\n", self.pipe("log", "c", want=0).stdout)

    def test_a_red_one_there_is_looked_at_again_in_a_folder_of_its_own(self):
        self.write("other/file.txt", "x\n")
        self.alike("cat other/file.txt", "sleep 0.2; ! test -e other", "true")
        r = self.pipe("run", "alike", "--cores", "4", "--keep-going", want=4)
        self.assertRegex(r.stdout, r"BROKEN  a  .*an input is missing in src: green with the whole repository in view")
        self.assertEqual({"a": "BROKEN", "b": "PASS", "c": "PASS"}, {n: self.verdicts()[n] for n in "abc"})

    def test_only_a_lab_step_gets_the_parts(self):
        self.write("run/parts.sh", '#!/bin/sh\necho "${PIPE_PARTS-none}" >"$PIPE_OUT/said"\n')
        self.steps("".join(f'[step.{k}]\nrun = "run/parts.sh"\nwhy = "says where the parts are"\nkind = "{k}"\nout = ["said"]\n' for k in ("lab", "check"))
                   + '[target.both]\nwhy = "both"\nsteps = ["lab", "check"]\n')
        self.pipe("run", "both", want=0)
        said = {}
        for k in ("lab", "check"):
            sha = self.result(k)["outputs"][0]["sha256"]
            with open(f"{self.store}/blob/{sha[:2]}/{sha}", encoding="utf-8") as f:
                said[k] = f.read().strip()
        self.assertEqual({"lab": f"{self.store}/part", "check": "none"}, said)

    def test_two_outputs_that_are_one_file(self):
        self.one('echo "echo hi" >"$PIPE_OUT/a"; chmod 755 "$PIPE_OUT/a"; ln "$PIPE_OUT/a" "$PIPE_OUT/b"', 'out = ["*"]', kind="build")
        self.pipe("run", "x", want=0)
        made = self.result("x")["outputs"]
        self.assertEqual([("a", "755"), ("b", "755")], [(o["path"], o["mode"]) for o in made])
        blob = f"{self.store}/blob/{made[0]['sha256'][:2]}/{made[0]['sha256']}"
        self.assertEqual(0o444, os.stat(blob).st_mode & 0o777, "the store's copy can be written to")

    def test_fresh_takes_nothing_out_of_an_object_cache_either(self):
        self.one('echo >>"$PIPE_CACHE/cc/seen"; cp "$PIPE_CACHE/cc/seen" "$PIPE_OUT/"', 'out = ["seen"]\ncache = ["cc"]', kind="build")
        for args, size in ((("run", "x"), 1), (("run", "x", "--fresh"), 1), (("run", "x", "--fresh"), 1)):
            self.pipe(*args, want=0)
            self.assertEqual(size, self.result("x")["outputs"][0]["size"], args)
        self.assertFalse(os.path.exists(f"{self.runs}/{self.newest_run()}/cache"))

    def test_no_effect_gives_out_what_was_built_outside_the_image(self):
        self.one(f"touch {self.home}/given", 'verify = "run/x.sh"\ndeps = ["says"]', kind="effect")
        said = self.pipe("run", "x", want=3, PIPE_SEAL="none").stdout
        self.assertIn("it would give out what was built outside the build image (header, prog): run it without PIPE_SEAL=none", said)
        self.assertIn("What they make counts only on this machine", said)
        self.assertFalse(os.path.exists(f"{self.home}/given"))
        self.assertIn("PIPE_SEAL is 'off', must be auto or none", self.pipe("run", "x", want=4, PIPE_SEAL="off").stdout)
        self.pipe("run", "x", want=0)  # as in every other test here: made-up steps


class TimingSteps(SmallBuild):
    def test_they_run_alone_and_last(self):
        names = [f"q{i}" for i in range(4)]
        steps = "".join(f'[step.{n}]\nrun = "run/wait.sh"\nwhy = "{n}"\nkind = "check"\nest_s = 1\n' for n in names)
        steps += "".join(f'[step.{n}]\nrun = "run/wait.sh"\nwhy = "{n}"\nkind = "check"\nclass = "timing"\nest_s = 100\n' for n in ("a1", "a2"))
        self.write("run/wait.sh", "#!/bin/sh\nsleep 0.4\n")
        self.steps(steps + f'[target.t]\nwhy = "t"\nsteps = {json.dumps(["a1", *names, "a2"])}\n')
        self.commit()
        # the forecast knows it: the four side by side, then the two one after the other
        self.assertIn("about 3m21s", self.pipe("plan", "t", "--cores", "4", want=0).stdout)
        self.pipe("run", "t", "--cores", "4", want=0)
        lines = [(e["ev"], e["step"]) for e in events(self) if e["ev"] in ("start", "end")]
        self.assertEqual(set(names), {s for ev, s in lines[:8]})
        self.assertEqual("start", lines[1][0], "the others run side by side")
        self.assertEqual([("start", "a1"), ("end", "a1"), ("start", "a2"), ("end", "a2")], lines[8:])

    def test_a_quick_red_build_step_that_others_wait_for_does_not_wait_for_the_end(self):
        """Packing sources took seconds, was red once, and the whole rest of a release waited 20 minutes for its second try."""
        self.write("run/red.sh", f'#!/bin/sh\nmkdir "{self.home}/$PIPE_STEP" 2>/dev/null && exit 1\ntouch "$PIPE_OUT/a.txt"\n')
        self.write("run/slow.sh", "#!/bin/sh\nsleep 4\n")
        self.steps("".join(f'[step.{n}]\nrun = "run/red.sh"\nwhy = "{n}"\nkind = "build"\nout = ["a.txt"]\nest_s = 1\n' for n in ("awaited", "last")) +
                   '[step.slow]\nrun = "run/slow.sh"\nwhy = "slow"\nkind = "check"\nest_s = 100\n'
                   '[step.after]\nrun = "run/slow.sh"\nwhy = "after"\nkind = "check"\ndeps = ["awaited"]\nest_s = 1\n'
                   '[target.t]\nwhy = "t"\nsteps = ["awaited", "last", "slow", "after"]\n')
        self.commit()
        self.pipe("run", "t", "--cores", "4", want=2)
        lines = [(e["ev"], e["step"]) for e in events(self) if e["ev"] in ("start", "end")]
        slow = lines.index(("end", "slow"))
        self.assertEqual((3, 1), (lines[:slow].count(("start", "awaited")), lines[:slow].count(("start", "last"))), lines)
        self.assertLess(lines.index(("end", "awaited")), slow, "a person knows of it while the rest still runs")
        self.assertEqual(3, lines.count(("start", "last")), "nobody waits for this one: alone, as before")

    def test_one_that_has_no_room_here_does_not_end_the_run_before_the_others(self):
        self.write("run/ok.sh", "#!/bin/sh\n")
        self.steps("".join(f'[step.{n}]\nrun = "run/ok.sh"\nwhy = "{n}"\nkind = "check"\nclass = "timing"\nest_s = {est}\nram_gb = {ram}\n'
                           for n, est, ram in (("a1", 300, 4000), ("a2", 200, 0.25), ("a3", 100, 0.25))) + '[target.t]\nwhy = "t"\nsteps = ["a1", "a2", "a3"]\n')
        self.commit()
        out = self.pipe("run", "t", "--keep-going", want=3).stdout
        self.assertEqual(["INFRA", "PASS", "PASS"], [e["verdict"] for e in events(self) if e["ev"] == "end"], out)


class APartOfADependency(SmallBuild):
    def setUp(self):
        super().setUp()
        self.one('cat "$PIPE_SRC/src/value.txt" >"$PIPE_OUT/a.txt"; cp src/word.h "$PIPE_OUT/b.txt"', 'src = ["src/value.txt", "src/word.h"]\nout = ["*"]',
                 kind="build", more="""
                 [step.a]
                 run = "run/see.sh a.txt"
                 why = "only a"
                 kind = "check"
                 deps = ["x:a.*"]
                 [step.packed]
                 run = "run/see.sh a.txt"
                 why = "a, packed"
                 kind = "build"
                 deps = ["x:a.*"]
                 [target.both]
                 why = "both"
                 steps = ["a", "packed"]
                 """)
        self.write("run/see.sh", '#!/bin/sh -e\ngot=$(ls "$PIPE_DEP/x")\necho "sees $got"\n[ "$got" = "$1" ]\n')
        self.commit()

    def test_it_sees_that_part_and_a_change_elsewhere_does_not_reach_it(self):
        self.pipe("run", "both", want=0)
        self.assertEqual("sees a.txt", self.pipe("log", "a", want=0).stdout.strip())
        key = self.result("a")["key"]
        self.write("src/word.h", "another\n")
        self.pipe("run", "both", want=0)
        self.assertEqual({"x", "a"}, {e["step"] for e in events(self) if e["ev"] == "start"}, "packed takes only a.txt, which did not change")
        self.assertEqual(key, self.result("a")["key"])
        self.write("src/value.txt", "43\n")
        self.assertRegex(self.pipe("run", "both", want=0).stdout, "PASS +packed +0")
        self.assertRegex(self.pipe("why", "packed", want=0).stdout, "output of x: ")

    def test_a_file_that_the_dependency_did_not_make(self):
        text = open(f"{self.repo}/pipeline/steps.toml", encoding="utf-8").read()
        self.write("pipeline/steps.toml", text.replace('deps = ["x:a.*"]', 'deps = ["x:c.*"]', 1))
        needle = "x made no file 'c.*', which its deps names"
        self.assertIn(needle, self.pipe("run", "both", want=4).stdout)
        self.assertEqual(("BROKEN", "PASS"), (self.result("a")["verdict"], self.result("packed")["verdict"]))
        self.assertIn(f"MISSING  a: a: {needle}", self.pipe("plan", "both", want=4).stdout)


class WhatThePersonSees(SmallBuild):
    def test_status_fits_one_screen_and_begins_with_the_answer(self):
        many = "".join(f'[step.t{i}]\nrun = "run/red.sh {i}"\nwhy = "number {i}"\nkind = "check"\n' for i in range(40))
        self.write("run/red.sh", "#!/bin/sh\necho red $1\nexit 1\n")
        self.steps(STEPS + many + '[target.many]\nwhy = "many"\nsteps = [' + ", ".join(f'"t{i}"' for i in range(40)) + "]\n")
        self.pipe("run", "many", want=1)
        lines = self.pipe("status", want=0).stdout.splitlines()
        self.assertRegex(lines[0], r"^RED  40 of 40   many @[0-9a-f]{7}\+   \d+s on box   \(0 passed, 40 red\)$")
        self.assertLessEqual(len(lines), 24)
        self.assertLessEqual(max(map(len, lines)), 118)
        self.assertIn("and 34 more", "\n".join(lines))
        d = json.loads(self.pipe("status", "--json", want=0).stdout)
        self.assertEqual((1, "FAIL", 40, None), (d["schema"], d["answer"], len(d["steps"]), d["version"]))

    def test_a_run_names_the_release_its_commit_is_made_for(self):
        for v in ("0.2.0-dev.9", "0.2.0-dev.10"):
            self.write(f"docs/kiln/release-notes/{v}.toml", "schema = 1\n")
        self.pipe("run", "all")
        self.assertEqual("0.2.0-dev.10", json.loads(self.pipe("status", "--json", want=0).stdout)["version"])

    def test_the_lines_of_the_checks_alone(self):
        self.write("tests/test_a.py", "import unittest\n\n\nclass A(unittest.TestCase):\n    def test_a(self):\n        self.fail('no')\n")
        self.pipe("run", "all", want=1)
        self.assertEqual(["FAIL  the unit tests (see pipe log unit)", "PASS  the program says 42"], self.pipe("status", "--checks", want=0).stdout.splitlines())
        self.pipe("status", "--checks", "--json", want=4)

    def test_commands_that_are_wrong(self):
        for args, needle in ((("run", "all", "--her"), "unrecognized arguments: --her"), (("run",), "required: target"), (("rnu",), "invalid choice"),
                             (("run", "al"), "Did you mean all"), (("run", "all", "--cores", "0"), "must be above 0"),
                             (("run", "all", "--input", "x"), "must be NAME=DIR"), (("run", "all", "--input", "x=/"), "no such input folder"),
                             (("check", "--full"), "no check has the tier"), (("lab", "run", "x"), "no scenario"), (("get", "1"), "arguments are required: --to"), (("go", "1"), "not a version"), (("hold", "1"), "--reason must say why"),
                             (("status",), "no run in"), (("log", "x"), "no run in"), (("accept", "says"), "required: --reason")):
            with self.subTest(args):
                self.assertIn(needle, self.pipe(*args, want=4).stdout)
        self.assertIn("is not in a git checkout", self.pipe("plan", "all", cwd="/", want=4).stdout)

    def test_step_files_that_are_wrong(self):
        self.steps(STEPS + '[step.y]\nrun = "run/says.sh"\nwhy = "y"\nkind = "check"\nlimits = 5\n')
        self.assertIn("pipeline/steps.toml: [step.y]: unknown field 'limits'. Did you mean limit_s?", self.pipe("plan", "all", want=4).stdout)
        self.steps(STEPS.replace('src = ["src/value.txt"]', 'src = ["src/value.txt"]\ndeps = ["prog"]'))
        self.assertIn("these steps wait for each other: header -> prog -> header", self.pipe("run", "all", want=4).stdout)

    def test_a_machine_that_lacks_something(self):
        self.one("true", 'needs = ["no-such-program"]')
        self.assertIn("MISSING  x: this machine does not offer no-such-program", self.pipe("plan", "x", want=3).stdout)
        self.pipe("run", "x", want=3)
        self.assertEqual("INFRA", self.result("x")["verdict"])
        self.pipe("run", "x", "--has", "no-such-program", want=0)
        self.one("true", "ram_gb = 4000")
        self.assertIn("needs 4000 GB of memory", self.pipe("plan", "x", want=3).stdout)
        self.assertIn("start it on a bigger one", self.pipe("run", "x", want=3).stdout)

    def test_it_takes_its_jobs_share_of_a_machine(self):
        self.one("true")
        self.assertRegex(self.pipe("run", "x", want=0, CMAKE_BUILD_PARALLEL_LEVEL="1").stdout, r" on box: 1 steps, .*, 1 cores, ")

    def test_a_fault_of_pipe_is_no_red_test(self):
        self.one("true")
        r = self.changed_pipe("execute.Engine.go = lambda *_: 1 / 0", "run", "x")
        self.assertEqual(3, r.returncode, r.stdout)
        self.assertRegex(r.stdout, "(?s)ZeroDivisionError.*pipe itself failed")


if __name__ == "__main__":
    unittest.main()
