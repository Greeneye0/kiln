# SPDX-License-Identifier: MIT
"""A run beside a build that still makes the input folder (--stages): what starts when, and every way in which such a build can go wrong."""
import hashlib
import json
import os
import signal
import subprocess
import sys
import time
import unittest

from tests.made_up import PIPE, MadeUp, events

COMMIT = "c" * 40
STEPS = '''
[input.release]
why = "what the build makes"
[stage.zip]
why = "a.zip"
[stage.setup]
why = "b.exe"
[stage.folder]
why = "everything else"

[target.all]
why = "everything"
steps = ["sums", "zip", "each", "both", "source"]

[step.sums]
run = "run/look.sh sums"
why = "the whole folder"
kind = "check"
src = ["release:**"]
cores = 4

[step.zip]
run = "run/look.sh zip"
why = "the zip of {release:a-*.zip}"
kind = "check"
src = ["release:a-*.zip"]
deps = ["stage:zip"]

[step.each]
discover = ["release:*.zip", "release:*.exe"]
name = "path"
run = "run/look.sh each {path}"
why = "each file"
kind = "check"

[step.both]
run = "run/look.sh both"
why = "zip and setup"
kind = "check"
src = ["release:a-*.zip", "release:b.exe"]
deps = ["stage:zip", "stage:setup"]
cores = 4

[step.source]
run = "run/look.sh source"
why = "the sources alone"
kind = "check"
'''
FILES = {"zip": {"a-1.0.zip": "the zip"}, "setup": {"b.exe": "the setup"}, "folder": {"README": "read me", "deep/c.txt": "c"}}


class Beside(MadeUp):
    def setUp(self):
        super().setUp()
        self.out, self.lists = f"{self.home}/out", f"{self.home}/lists"
        os.makedirs(self.out)
        os.makedirs(self.lists)
        self.write("run/look.sh", '#!/bin/sh -e\ncd "$PIPE_IN/release" 2>/dev/null || { echo "$1 $PIPE_CORES"; exit; }\nfind . -type f | sort | xargs cat\necho "$1 $PIPE_CORES"\n')
        self.steps(STEPS)
        self.commit()

    def files(self, stage, files=None):
        rows = []
        for path, text in (files or FILES[stage]).items():
            os.makedirs(os.path.dirname(f"{self.out}/{path}"), exist_ok=True)
            with open(f"{self.out}/{path}", "w", encoding="ascii") as f:
                f.write(text)
            rows.append([path, "644", hashlib.sha256(text.encode()).hexdigest()])
        return rows

    def lists_(self, stage, rows, **other):
        with open(f"{self.lists}/{stage}.new", "w", encoding="ascii") as f:
            json.dump({"schema": 1, "stage": stage, "commit": COMMIT, "inputs": {"release": rows}, **other}, f)
        os.rename(f"{self.lists}/{stage}.new", f"{self.lists}/{stage}.json")

    def stage(self, stage):
        self.lists_(stage, self.files(stage))

    ARGS = ("run", "all", "--cores", "4")

    def begin(self, *more):
        p = subprocess.Popen([sys.executable, f"{PIPE}/pipe", *self.ARGS, "--input", f"release={self.out}", "--stages", self.lists, *more],
                             cwd=self.repo, env=self.env(), text=True, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
        self.addCleanup(lambda: (p.kill(), p.communicate()))
        return p

    def ends(self, p, want):
        out = p.communicate(timeout=50)[0]
        self.assertEqual(want, p.returncode, out)
        return out

    def ended(self):
        return {e["step"] for e in events(self) if e["ev"] == "end"} if os.path.isdir(self.runs) and any(
            os.path.exists(f"{self.runs}/{n}/plan.json") for n in os.listdir(self.runs)) else set()

    def until(self, *steps):
        """Waits until exactly these have ended, and looks a moment later whether that is still all."""
        end = time.monotonic() + 30
        while self.ended() != set(steps):
            self.assertLess(time.monotonic(), end, f"ended: {self.ended()}")
            time.sleep(0.05)
        time.sleep(1.5)
        self.assertEqual(set(steps), self.ended())

    def begun(self, p):
        """Waits until this very engine has begun. What has ended says nothing about it when it goes on with the run of one before."""
        end = time.monotonic() + 30
        while not any(e["ev"] == "begin" and e["pid"] == p.pid for e in events(self)):
            self.assertLess(time.monotonic(), end, "it did not begin")
            time.sleep(0.05)

    def keys(self):
        return {e["step"]: e["key"] for e in events(self) if e["ev"] == "end"}


class AsItGoes(Beside):
    def test_each_step_when_its_files_are_there_and_the_same_run_in_the_end(self):
        p = self.begin("--early-cores", "2")
        self.until("source")
        self.assertIn("the build beside it still makes: zip, setup, folder", self.pipe("status", want=0).stdout)
        self.files("zip")
        self.until("source")   # it lies there, but its stage has not said that it is finished
        self.stage("zip")
        self.until("source", "zip", "each/a-1.0.zip")
        self.stage("setup")
        self.until("source", "zip", "each/a-1.0.zip", "each/b.exe", "both")
        self.stage("folder")
        out = self.ends(p, 0)
        self.assertIn("the build has finished folder: 1 more steps can start, and that was all of it", out)
        self.assertEqual(["zip", "setup", "folder"], [e["stage"] for e in events(self) if e["ev"] == "stage"])
        cores = {e["step"]: e["cores"] for e in events(self) if e["ev"] == "start"}
        self.assertLessEqual(cores["both"], 2, "the build was still at work")
        self.assertEqual(4, cores["sums"], "it was not any more, and nothing ran beside this one")
        lines, keys = self.pipe("status", "--checks", want=0).stdout, self.keys()
        self.assertEqual("PASS  the whole folder\nPASS  the zip of 1.0\nPASS  each file\nPASS  zip and setup\nPASS  the sources alone\n", lines)
        # the same as a run on the finished folder
        self.pipe(*self.ARGS, "--input", f"release={self.out}", want=0)
        self.assertEqual((lines, keys), (self.pipe("status", "--checks", want=0).stdout, self.keys()))

    def test_a_folder_that_was_finished_before(self):
        for s in FILES:
            self.stage(s)
        self.ends(self.begin(), 0)
        self.assertEqual(6, len(self.ended()))

    def test_killed_and_stopped_it_goes_on_with_the_run(self):
        self.stage("zip")
        for how, code in ((signal.SIGKILL, -9), (signal.SIGTERM, 5)):
            p = self.begin()
            self.until("source", "zip", "each/a-1.0.zip")
            self.begun(p)   # before that a signal ends it like any program (-15), which is no answer of an engine
            p.send_signal(how)
            self.assertEqual(code, p.wait(20))
        self.assertEqual("it was ended here with SIGTERM", events(self)[-1]["message"])
        self.stage("setup")
        p = self.begin()
        self.stage("folder")
        self.assertIn("goes on with run", self.ends(p, 0))
        began = [e["step"] for e in events(self) if e["ev"] == "start"]
        self.assertEqual((6, 6), (len(began), len(set(began))), "nothing ran twice")

    def test_a_build_that_goes_on_after_an_answer(self):
        """Red, mended and built again: what passed and has the same files is not looked at again, the red one is."""
        count = f'echo "$1" >>{self.home}/count\n'
        self.write("run/look.sh", f'#!/bin/sh -e\n{count}[ "$1" != both ] || grep -q mended "$PIPE_IN/release/b.exe"\n')
        for s in FILES:
            self.stage(s)
        self.ends(self.begin(), 1)
        os.unlink(f"{self.home}/count")
        for s in FILES:
            os.unlink(f"{self.lists}/{s}.json")
        self.stage("zip")
        p = self.begin()
        self.until("source", "zip", "each/a-1.0.zip")
        self.assertFalse(os.path.exists(f"{self.home}/count"), "they ran again")
        self.lists_("setup", self.files("setup", {"b.exe": "mended"}))
        self.stage("folder")
        self.ends(p, 0)
        with open(f"{self.home}/count", encoding="ascii") as f:
            self.assertEqual(["both", "each", "sums"], sorted(f.read().split()))
        self.assertIn("as it was in all-", json.dumps(events(self)))
        # and without --stages every check runs, as always
        os.unlink(f"{self.home}/count")
        for _ in range(2):
            self.pipe(*self.ARGS, "--input", f"release={self.out}", want=0)
        with open(f"{self.home}/count", encoding="ascii") as f:
            self.assertEqual(12, len(f.read().split()))

    def tried(self, step):
        return [e["ev"] for e in events(self) if e.get("step") == step and e["ev"] in ("start", "again", "end")]

    def test_a_red_step_is_told_at_once_and_tried_again_when_the_build_is_over(self):
        self.write("run/look.sh", '#!/bin/sh -e\n[ "$1" != zip ]\n')
        p = self.begin()
        self.stage("zip")
        self.until("source", "each/a-1.0.zip")
        self.assertEqual(["start", "again"], self.tried("zip"), "its second try has the build beside it too")
        self.stage("setup")
        self.stage("folder")
        self.assertIn("FAIL  the zip of 1.0 (see pipe log zip)", self.ends(p, 1))
        self.assertEqual(["start", "again", "start", "end"], self.tried("zip"))
        self.assertEqual(6, len(self.ended()))

    def test_a_step_that_is_only_red_beside_the_build(self):
        """Too slow for its limit there, for example: no answer (UNSURE), so whoever started this looks once more at the finished folder."""
        self.write("run/look.sh", f'#!/bin/sh -e\n[ "$1" != zip ] || [ -e {self.home}/over ] || sleep 9\n')
        self.steps(STEPS.replace('deps = ["stage:zip"]', 'deps = ["stage:zip"]\nlimit_s = 1'))
        p = self.begin()
        self.stage("zip")
        self.until("source", "each/a-1.0.zip")
        open(f"{self.home}/over", "w").close()
        self.stage("setup")
        self.stage("folder")
        self.assertIn("red, then green with the same inputs. First: ran longer than", self.ends(p, 2))
        self.pipe(*self.ARGS, "--input", f"release={self.out}", want=0)
        self.assertIn("red before with the same inputs", self.pipe("status", want=0).stdout)

    def test_it_waits_for_no_stage_without_the_option(self):
        self.files("zip")
        out = self.pipe("run", "zip", "--input", f"release={self.out}", want=0).stdout
        self.assertIn("PASS  the zip of 1.0", out)


class Wrong(Beside):
    def goes_wrong(self, words, code=3):
        out = self.ends(self.begin(), code)
        self.assertIn(words, out)
        return out

    def test_a_step_that_does_not_name_all_of_its_stages(self):
        self.steps(STEPS.replace('src = ["release:a-*.zip"]', 'src = ["release:**"]'))
        p = self.begin()
        self.stage("zip")
        self.until("source", "zip", "each/a-1.0.zip")
        self.stage("setup")
        self.assertIn('[zip] could start before all of its files were there (release:b.exe came later): its deps must name the stage that makes them, '
                      'as "stage:NAME"', self.ends(p, 4))

    def test_a_file_that_is_not_what_its_list_says(self):
        rows = self.files("zip")
        with open(f"{self.out}/a-1.0.zip", "a", encoding="ascii") as f:
            f.write("!")
        self.lists_("zip", rows)
        self.goes_wrong("a-1.0.zip is not the file that its stage listed")

    def test_a_file_that_changes_after_it_was_listed(self):
        self.stage("zip")
        p = self.begin()
        self.until("source", "zip", "each/a-1.0.zip")
        self.files("zip", {"a-1.0.zip": "another"})
        self.stage("setup")
        self.assertIn("a-1.0.zip changed after its stage had listed it", self.ends(p, 3))

    def test_a_red_step_is_no_answer_when_the_build_goes_wrong(self):
        """What it looked at is not what the build makes in the end."""
        self.write("run/look.sh", '#!/bin/sh -e\n[ "$1" != zip ]\n')
        self.stage("zip")
        p = self.begin()
        self.until("source", "each/a-1.0.zip")
        self.files("zip", {"a-1.0.zip": "another"})
        self.stage("setup")
        self.assertIn("a-1.0.zip changed after its stage had listed it", self.ends(p, 3))
        self.assertEqual("FAIL", self.result("zip")["verdict"], "it is written down all the same")

    def test_a_file_that_changes_after_the_last_stage(self):
        self.write("run/look.sh", f'#!/bin/sh -e\n[ "$1" != sums ] || while [ ! -e {self.home}/changed ]; do sleep 0.05; done\n')
        for s in FILES:
            self.stage(s)
        p = self.begin("--cores", "8")   # room for the others beside the one that waits
        self.until("source", "zip", "each/a-1.0.zip", "each/b.exe", "both")
        self.files("zip", {"a-1.0.zip": "another"})
        open(f"{self.home}/changed", "w").close()
        self.assertIn("a-1.0.zip changed after its stage had listed it", self.ends(p, 3))

    def test_another_content_in_a_later_list(self):
        self.stage("zip")
        self.lists_("folder", [["a-1.0.zip", "644", "0" * 64]])
        self.goes_wrong("release:a-1.0.zip is another file in the list of folder than in an earlier one")

    def test_a_file_that_nobody_lists(self):
        self.files("folder", {"left-over": "x"})
        for s in FILES:
            self.stage(s)
        self.goes_wrong("left-over: no stage listed this file, so no step would look at it")

    def test_a_listed_file_that_is_not_there(self):
        self.lists_("zip", [["a-1.0.zip", "644", "0" * 64]])
        self.goes_wrong("a-1.0.zip is listed by its stage and is not there")

    def test_the_mode(self):
        self.lists_("zip", [[p, "755", s] for p, _, s in self.files("zip")])
        self.goes_wrong("release:a-1.0.zip has the mode 644, its list says 755")

    def test_lists_of_two_builds(self):
        self.stage("zip")
        self.lists_("setup", self.files("setup"), commit="d" * 40)
        self.goes_wrong(f"is of the commit {'d' * 40}, the stages before it of {COMMIT}")

    def test_lists_that_are_none(self):
        self.lists_("zip", [], schema=2)
        self.goes_wrong("format 2, this pipe knows 1", 4)
        for rows in ([["../x", "644", "0" * 64]], [["x", "777", "0" * 64]], [["x", "644", "0"]], [["x", "644"]], [7], 7):
            with self.subTest(rows=rows):
                self.lists_("zip", rows)
                self.goes_wrong("must hold schema, stage (zip), commit and inputs", 4)
        with open(f"{self.lists}/zip.json", "w", encoding="ascii") as f:
            f.write('{"schema": 1, "sta')
        self.goes_wrong("zip.json is not JSON")
        os.unlink(f"{self.lists}/zip.json")
        self.lists_("zap", [])
        self.goes_wrong("lists the stage 'zap', which pipeline/steps.toml does not have", 4)

    def test_what_it_does_not_go_with(self):
        for more in (("--ahead",), ("--post", self.home)):
            self.assertIn("--stages goes with neither", self.pipe("run", "all", "--stages", self.lists, *more, want=4).stdout)
        self.assertIn("--early-cores (above 0) with --stages only", self.pipe("run", "all", "--early-cores", "2", want=4).stdout)
        self.assertIn("no such folder", self.pipe("run", "all", "--stages", f"{self.home}/none", "--input", f"release={self.out}", want=4).stdout)


if __name__ == "__main__":
    unittest.main()
