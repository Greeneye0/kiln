# SPDX-License-Identifier: MIT
"""A run that outlives the connection it was started over, and effects that wait for their machine."""
import json
import os
import shutil
import subprocess
import sys
import time
import unittest

from tests.made_up import PIPE
from tests.made_up_door import EFFECT, SLOW, Several


class Effects(Several):
    def setUp(self):
        super().setUp()
        self.slow(0, EFFECT, '"after"')
        self.write("run/sign.sh", f'#!/bin/sh -e\n[ "$1" = verify ] && exec test -s "$PIPE_OUT/signed"\necho x >>"{self.home}/ran-sign"\n'
                                  '"$PIPE_DEP/prog/bin/prog" >"$PIPE_OUT/signed"\n')
        self.write("run/after.sh", '#!/bin/sh -e\ngrep -q 42 "$PIPE_DEP/sign/signed"\n')
        self.commit()

    def test_an_effect_waits_for_its_machine(self):
        p = self.home_run(wait=False)
        self.until(lambda: any(e["ev"] == "wait" for e in self.lines()), "the effect waits")
        status = subprocess.run([sys.executable, f"{self.repo}/tools/pipe/pipe", "status"], cwd=self.repo, env=self.place("one"), capture_output=True, text=True)
        self.assertIn("waits for the pc: sign", status.stdout)
        self.assertEqual(0, self.ran("sign"))
        self.helper("pc", "all", "--kinds", "effect", "--has", "pc")
        self.ended(p, "one")
        self.assertEqual(("pc", "one"), (self.where()["sign"], self.where()["after"]))
        self.assertEqual(1, self.ran("sign"))

    def test_nobody_comes(self):
        self.home_run(want=3, PIPE_PC_WAIT_S="1")
        self.assertIn("this machine does not offer pc", self.said("one"))

    def test_a_step_that_was_never_started_is_not_green(self):
        with open(f"{self.repo}/tools/pipe/execute.py", "a", encoding="utf-8") as f:   # a fault planted in the engine's loop
            f.write("\n\nEngine._waits_for_others = lambda self: False\n")
        self.commit()
        self.home_run(want=3)

    def test_without_a_door_it_does_not_wait(self):
        p = self.start("one", "run", "all")
        self.ended(p, "one", 3)


class Hold(Several):
    def test_the_connection_ends_and_the_run_goes_on(self):
        self.slow(5)
        self.door.connect("", self.box("one"))
        words = ("hold", "--post", self.box("one"), "--unit", "t1", "--", "run", "all", "--cores", "2", "--ram-gb", "2")
        first = self.start("one", *words, PIPE_DETACH="process")
        self.until(lambda: self.ran(1) + self.ran(2) >= 1, "the first slow step")
        self.kill(first)
        self.door.cut("")
        time.sleep(1)
        self.door.connect("", self.box("one"))
        second = self.start("one", *words, PIPE_DETACH="process")
        self.ended(second, "one")
        self.until(lambda: self.door.engine == ("none", {"exit": 0, "error": ""}), "the engine's end at the door")
        self.assertEqual((1, 1), (self.ran(1), self.ran(2)), "nothing ran twice")
        events = [json.loads(x) for x in self.door.journal[""][1].splitlines()]
        self.assertEqual(self.lines(), events, "the door has the whole journal, across both connections")
        self.assertEqual("PASS", self.door.results["slow1"][0]["verdict"])

    def test_an_engine_that_dies_is_started_again(self):
        self.slow(3)
        p = self.start("one", "hold", "--post", self.box("one"), "--unit", "t2", "--", "run", "all", "--cores", "2", PIPE_DETACH="process", PIPE_DOOR_FIRST_S="1")
        self.until(lambda: any(e["ev"] == "start" and e["step"].startswith("slow") for e in self.lines()), "a slow step")
        os.kill(self.lines()[0]["pid"], 9)
        self.ended(p, "one")
        begins = [e["ev"] for e in self.lines()].count("begin")
        self.assertEqual(2, begins)

    def test_what_was_accepted_elsewhere_counts(self):
        self.slow(0, target='"says"')
        self.write("run/says.sh", '#!/bin/sh\necho \'{"verdict": "UNSURE", "message": "no baseline"}\' >"$PIPE_REPORT"\n')
        self.commit()
        self.home_run(want=2)
        self.door.cut("")
        r = self.made()["says"]
        self.door.accepted = [{"schema": 1, "t": "2026-01-02T03:04:05Z", "step": "says", "key": r["key"], "reason": "seen", "by": "t"}]
        self.home_run(machine="two")
        self.assertIn("accepted  says: seen (t)", self.said("two"))

    def red_once(self, first="exit 1", then="exit 0"):
        """slow1 is red the first time it runs, wherever that is, and then as `then` says."""
        self.write("run/slow.sh", f'''
            #!/bin/bash
            echo $$ >>"{self.home}/ran-$1"
            [ "$1" = 1 ] || {{ sleep 1; exit 0; }}
            [ "$(wc -l <"{self.home}/ran-1")" = 1 ] && {{ echo broken; {first}; }}
            {then}
            ''')
        self.commit()

    def moved(self, p):
        """The machine of the run is switched off, and the run goes on on another one."""
        self.kill(p)
        time.sleep(0.5)
        self.door.machine_is_gone()

    def test_a_red_try_counts_on_the_next_machine_too(self):
        self.slow(0, target='"slow1"')
        self.red_once(then=f'[ "$(wc -l <"{self.home}/ran-1")" = 2 ] && sleep 30; exit 0')
        p = self.home_run(wait=False)
        self.until(lambda: self.ran(1) == 2 and any(e["ev"] == "again" for e in map(json.loads, self.door.journal.get("", (0, ""))[1].splitlines())), "the second try")
        self.moved(p)
        self.home_run(machine="two", want=2)
        r = self.made("two")["slow1"]
        self.assertEqual("UNSURE", r["verdict"])
        self.assertIn("red, then green with the same inputs", r["findings"][0]["message"])
        self.assertEqual("FAIL", r["tries"][0]["verdict"])

    def test_the_door_gets_the_end_of_every_try(self):
        """A person who decides about an UNSURE step reads why it was red: that is the first try's log, not the last one's."""
        self.slow(0, target='"slow1"')
        self.red_once(first="yes | head -c 400000; echo it broke; exit 1", then="echo fine; exit 0")
        self.home_run(want=2)
        self.until(lambda: self.door.engine and self.door.engine[0] == "none", "the end at the door")
        r, log = self.door.results["slow1"]
        self.assertEqual("UNSURE", r["verdict"])
        self.assertRegex(log, r"(?s)^--- try 1 of 3: FAIL.*it broke\n--- try 2 of 3: PASS.*fine\n--- try 3 of 3: UNSURE")
        self.assertLess(len(log), 201_000)

    def test_a_red_step_stays_red_on_the_next_machine(self):
        self.slow(0)
        self.write("run/slow.sh", f'#!/bin/bash\necho $$ >>"{self.home}/ran-$1"\n[ $1 = 2 ] || [ "$(wc -l <"{self.home}/ran-1")" -gt 2 ]\n')
        self.commit()
        self.home_run(want=1)
        self.until(lambda: self.door.engine and self.door.engine[0] == "none", "the end at the door")
        self.door.machine_is_gone()
        self.door.events = [e for e in self.door.events if e["ev"] != "done"]   # it was switched off a moment before its end
        self.home_run(machine="two", want=1)
        self.assertEqual("FAIL", self.made("two")["slow1"]["verdict"])
        self.assertEqual(2, self.ran(1), "it would be green now, and is not run again")
        self.assertEqual("PASS", self.made("two")["slow2"]["verdict"])

    def write_out(self, name):
        with open(f"{self.home}/{name}", "w", encoding="utf-8"):
            pass

    def test_an_effect_that_happened_is_not_done_again(self):
        self.slow(30, SLOW + EFFECT.replace('needs = ["pc"]\n', ""), '"after", "slow1"')
        self.write("run/sign.sh", f'#!/bin/sh -e\n[ "$1" = verify ] && exec test -s "$PIPE_OUT/signed"\necho x >>"{self.home}/ran-sign"\necho 42 >"$PIPE_OUT/signed"\n')
        self.write("run/after.sh", '#!/bin/sh -e\ngrep -q 42 "$PIPE_DEP/sign/signed"\n')
        self.write("run/slow.sh", f'#!/bin/sh\necho $$ >>"{self.home}/ran-1"\n[ -e "{self.home}/go" ] || sleep 30\n')
        self.commit()
        p = self.home_run(wait=False)
        self.until(lambda: "after" in self.door.results and "sign" in self.door.results and self.ran(1), "the effect and what comes after it")
        self.until(lambda: f"blob/{self.door.results['sign'][0]['outputs'][0]['sha256']}" in self.bucket.objects, "what the effect made, in the shared store")
        self.moved(p)
        self.write_out("go")
        self.home_run(machine="two")
        self.assertEqual((1, "PASS"), (self.ran("sign"), self.made("two")["sign"]["verdict"]))
        self.assertNotIn("after", self.where("two"), "a check that passed there has its answer")
        self.assertEqual("PASS", self.made("two")["after"]["verdict"])

    def test_a_full_check_goes_on_after_an_accept(self):
        """Its green checks ran in this very run: on a machine that knows nothing of them they are not run again, though it takes nothing from the store."""
        self.slow(0)
        self.red_once(then="exit 0")
        words = ("all", "--again-checks", "--keep-going")
        self.home_run(*words, want=2)
        self.until(lambda: self.door.engine and self.door.engine[0] == "none", "the end at the door")
        ran = self.ran(2)
        r = self.door.results["slow1"][0]
        self.door.machine_is_gone()
        self.door.accepted = [{"schema": 1, "t": r["began"], "step": "slow1", "key": r["key"], "reason": "a busy machine", "by": "somebody"}]
        self.home_run(*words, machine="two")
        self.assertEqual((ran, "PASS", "UNSURE"), (self.ran(2), self.made("two")["slow2"]["verdict"], self.made("two")["slow1"]["verdict"]))
        self.assertNotIn("slow2", self.where("two"))

    def test_a_door_that_is_silent_for_a_moment_is_asked_again(self):
        self.slow(0, target='"slow1"')
        self.red_once("exit 1", f'[ -e "{self.home}/go" ]')
        self.home_run(want=1)
        self.until(lambda: "slow1" in self.door.results, "the red result at the door")
        self.door.cut("")
        self.door.red, self.door.results = [r for r, _ in self.door.results.values()], {}
        self.write_out("go")
        asked, tells = [], self.door.ask_before
        self.door.ask_before = lambda *a: asked.append(1) or ({"no": "not now"} if len(asked) < 3 else tells(*a))
        self.home_run(machine="two")
        self.assertIn("red before with the same inputs: FAIL", self.said("two"))

    def test_red_in_an_earlier_run_is_said(self):
        self.slow(0, target='"slow1"')
        self.red_once("exit 1", f'[ -e "{self.home}/go" ]')
        self.home_run(want=1)
        self.until(lambda: "slow1" in self.door.results, "the red result at the door")
        self.door.cut("")
        self.door.red, self.door.results = [r for r, _ in self.door.results.values()], {}
        self.write_out("go")
        self.home_run(machine="two")
        self.assertIn("red before with the same inputs: FAIL", self.said("two"))

    def test_the_end_is_told_after_the_whole_journal(self):
        """Also a long one with bytes in it that are no text; and both sides count its bytes alike."""
        self.home_run(connect=False, PIPE_DOOR_FIRST_S="0.1")
        runs = f"{self.home}/one/runs"
        path = f"{runs}/{self.newest_run(runs)}/journal.jsonl"
        with open(path, "ab") as f:
            for n in range(30):
                f.write(b'{"ev": "x", "text": "' + b"\xff\xc3" * 80_000 + b'"}\n')
        self.door.connect("", self.box("one"))
        self.until(lambda: self.door.engine and self.door.engine[0] == "none", "the end")
        so_far, text = self.door.journal[""]
        self.assertEqual(os.path.getsize(path), so_far, "nothing of it is missing when the end is told")
        self.assertEqual(os.path.getsize(path), len(text.encode()))

    def test_the_engines_checkout_has_the_recipe_of_the_build_image(self):
        """The steps' files come from git. The image's digest, and the image where it is not there yet, come from the engine's own folder."""
        import hold
        image = "pipeline/image"
        shutil.copytree(f"{os.path.dirname(os.path.dirname(PIPE))}/{image}", f"{self.repo}/{image}", ignore=shutil.ignore_patterns("__pycache__"))
        subprocess.run(["chmod", "-R", "u+w", f"{self.repo}/{image}"], check=True)   # inside a step the original is read only
        self.commit()
        hold.checkout(self.repo, self.git("rev-parse", "HEAD"), f"{self.home}/tree")
        r = subprocess.run([sys.executable, "-c", "import sys; sys.path.insert(0, sys.argv[1]); import seal; print(seal.digest())", f"{self.home}/tree/tools/pipe"],
                           capture_output=True, text=True)
        self.assertRegex(r.stdout, "^[0-9a-f]{64}\n$", r.stderr[-600:])
        self.assertEqual([], [p for p in self.git("ls-files", image).split("\n") if not os.path.exists(f"{self.home}/tree/{p}")])

    def test_the_engines_checkout_says_whether_the_release_is_held(self):
        """The engine asks the data file before every step, and one that cannot be read holds the release. Here and in the door's checkout on the PC it is left
        out on purpose: then the commit's counts. One that somebody took away does not."""
        import hold
        import release
        for version, held in ("1.2.3", ""), ("1.2.4", "wait for the notes"):
            self.write(release.data_path(version), f'schema = 1\nversion = "{version}"\nhold = "{held}"\n')
        self.commit()
        hold.checkout(self.repo, self.git("rev-parse", "HEAD"), f"{self.home}/tree")
        self.assertEqual(["", "wait for the notes"], [release.held_in_data(f"{self.home}/tree", v) for v in ("1.2.3", "1.2.4")])
        self.write(release.data_path("1.2.3"), 'hold = "said on the disk"\n')
        os.unlink(f"{self.repo}/{release.data_path('1.2.4')}")
        self.assertEqual("said on the disk", release.held_in_data(self.repo, "1.2.3"))
        self.assertIn("1.2.4.toml cannot be read", release.held_in_data(self.repo, "1.2.4"))

    def test_the_unit_has_an_end_of_its_own(self):
        from unittest import mock

        import hold
        with mock.patch.object(hold.subprocess, "run") as run, mock.patch.dict(os.environ, {"XDG_RUNTIME_DIR": self.home, "PIPE_SLICE": "", "KILN_LAB_GAME": "/a/game", "KILN_OTHER": "x"}), \
                mock.patch("hold.os.path.exists", return_value=True):
            run.return_value.returncode = 0
            hold.start("u", self.repo, ["run", "all"], f"{self.home}/log")
        words = run.call_args.args[0]
        self.assertIn(f"RuntimeMaxSec={8 * 3600}", words)
        self.assertIn("KillMode=mixed", words)
        self.assertIn("--setenv=KILN_LAB_GAME=/a/game", words, "the labs of this machine take the game from there")
        self.assertNotIn("KILN_OTHER", " ".join(words))

    def test_the_door_says_stop(self):
        """A cold run hears it too, though it has no helpers."""
        self.slow(30)
        for machine, words in (("one", ()), ("two", ("--cold",))):
            p = self.home_run("all", *words, machine=machine, wait=False)
            self.until(lambda m=machine: any(e["ev"] == "start" and e["step"].startswith("slow") for e in self.lines(m)), "a slow step")
            self.door._say(self.door.talks[""], message={"schema": 1, "stop": 1})
            self.ended(p, machine, 5, 20)
            self.assertEqual(("STOPPED", "its door said stop"), tuple(self.lines(machine)[-1][k] for k in ("verdict", "message")))
            self.door.cut("")

    def test_what_killed_ones_left_is_tidied(self):
        """The folder of a killed helper goes when the next one starts, the rest after a time. What is in use stays."""
        import fcntl
        import tempfile
        from unittest import mock

        import hold
        place, temp, ago = f"{self.home}/tidy", f"{self.home}/temp", time.time() - 15 * 86400

        def folder(path, old=False, closed=False):
            os.makedirs(f"{path}/in")
            if closed:
                os.chmod(path, 0o555)
            if old:
                os.utime(path, (ago, ago))
            return path
        boxes = {n: folder(f"{place}/.post/{n}", n.startswith("old")) for n in ("killed", "busy", "old", "old-busy")}
        work = {n: folder(hold.work_folder(place, b), closed=True) for n, b in boxes.items() if n in ("killed", "busy")}
        rest = {n: folder(f"{where}/{n}", "old" in n) for where, n in ((f"{place}/.trees", "old"), (f"{place}/.trees", "new"), (place, ".work-old"), (place, ".work-new"),
                                                                     (place, "run-old"), (temp, "pipe-tree-old"), (temp, "pipe-tree-new"), (temp, "other-old"))}
        for n in ("busy", "old-busy"):
            f = open(f"{boxes[n]}/lock", "w")
            self.addCleanup(f.close)
            fcntl.flock(f, fcntl.LOCK_EX)
        self.addCleanup(os.chmod, work["busy"], 0o755)
        os.utime(boxes["old"], (ago, ago))
        os.utime(boxes["old-busy"], (ago, ago))
        with mock.patch.dict(os.environ, PIPE_RUNS=place), mock.patch.object(tempfile, "tempdir", temp):
            hold.tidy(self.repo)
        there = lambda d: sorted(n for n, p in d.items() if os.path.exists(p))
        self.assertEqual(["busy", "killed", "old-busy"], there(boxes))
        self.assertEqual(["busy"], there(work))
        self.assertEqual([".work-new", "new", "other-old", "pipe-tree-new", "run-old"], there(rest))

    def test_a_target_that_does_not_exist_is_said_at_once(self):
        p = self.start("one", "hold", "--post", self.box("one"), "--unit", "t3", "--", "run", "nothing", PIPE_DETACH="process")
        self.ended(p, "one")
        with open(f"{self.box('one')}/end.json", encoding="utf-8") as f:
            end = json.load(f)
        self.assertEqual(4, end["exit"])
        self.assertIn("nothing", end["error"])


if __name__ == "__main__":
    unittest.main()
