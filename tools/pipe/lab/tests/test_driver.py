# SPDX-License-Identifier: MIT
"""Old drivers: programs of their own that start and stop the server and print PASS and FAIL (driver.py), on the fake server."""
import json
import os
from pathlib import Path
import signal
import subprocess
import sys
import tempfile
import textwrap
import unittest
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parent))
from world import PIPE, Running, World, put  # noqa: E402
from lab import driver, judge, parts, scenario as scenarios, verbs  # noqa: E402

HEAD = '''
import json, os, subprocess, sys, time
lab, out = os.environ["KILN_LAB_DIR"], os.environ["KILN_LAB_OUT"]
def ctl(op):
    r = subprocess.run([os.environ["KILN_LAB_CTL"], op], capture_output=True, text=True)
    return r.returncode, r.stdout.strip()
def check(what, ok):
    print(time.strftime("%H:%M:%S"), "PASS" if ok else "FAIL", what, flush=True)
def log(name="kiln.log"):
    return open(f"{lab}/kiln/logs/{name}").read()
'''


def scenario(start=True, within=15, run=None, more="", mods=()):
    return f'''
schema  = 1
id      = "old.driver"
about   = "An old driver"
level   = "server"
touches = ["native/**"]
limit_s = 20
[server]
new  = true
mods = {json.dumps(list(mods))}
[[step]]
do = "old_driver"
run = {json.dumps(run or ["python3", "{here}/old.py"])}
within_s = {within}
start = {json.dumps(start)}
{more}
[[fact]]
id = "what the driver checks"
expect = "driver()"
'''


class Lines(unittest.TestCase):
    def test_what_counts_as_a_fact(self):
        text = textwrap.dedent('''
            10:46:00 PASS the bot stands in the field
            10:48:42 FAIL the gate opens when asked ({"ok": true})
            props: PASS the bot is in game
            [mod:wind-test] PASS wind.available: True
            PASS the server started
            FAILED oldload: with the same stones
              props: PASS the lamp burns
              FAIL the door opens
              289.9 FAIL stop: exit 0
            [FAIL] the bell rings
            06:50:35 [One] PASS the bot waits
              | [I 23:25:45.773] [mod:old] old: PASS a line of a log that it shows
            03:52:14 point     PASS FAIL SKIP ERROR
            print(("PASS " if ok else "FAIL ") + what)
            RESULT: 1 FAIL
            everything PASS
            ''')
        self.assertEqual([(w[:20], ok) for w, ok in driver.checks(text)],
                         [("the bot stands in th", True), ("the gate opens when ", False), ("the bot is in game", True), ("wind.available: True", True),
                          ("the server started", True), ("oldload: with the sa", False), ("the lamp burns", True), ("the door opens", False), ("stop: exit 0", False),
                          ("the bell rings", False), ("the bot waits", True)])

    def facts(self, text, code=0, start=1):
        folder = Path(self.enterContext(tempfile.TemporaryDirectory()))
        put(folder / "driver-1.txt", text)
        record = judge.Record(folder)
        record.start, record.events = start, [dict(event="driver.ended", code=code, file="driver-1.txt")]
        got = driver.facts(record)
        return {True: True, False: False}.get(got.value(), None), got.words()

    def test_when_they_hold(self):
        self.assertEqual(self.facts("PASS a\nPASS b\nRESULT 2 passed, 0 failed\n")[0], True)
        for text, code, start, ok, words in (("PASS a\nFAIL b\n", 1, 1, False, "b"), ("PASS a\nFAIL b\n", 0, 1, False, "b"),
                                             ("all is well\n", 0, 1, None, "names no facts"), ("", 1, 1, None, "names no facts"),
                                             ("PASS a\n", 1, 1, None, "does not say what failed"), ("PASS a\n", -9, 1, None, "ended with -9"),
                                             ("PASS a\nRESULT 1 passed, 2 failed\n", 0, 1, False, "something failed"),
                                             ("props: PASS a\nprops: done pass=1 fail=1\n", 0, 1, False, "something failed"),
                                             ("PASS a\nRESULT 1 passed, 0 failed, stopped early\n", 0, 1, None, "stopped early"),
                                             ("PASS a\n", 0, 0, None, "no server ever ran")):
            with self.subTest(text=text, code=code):
                got, said = self.facts(text, code, start)
                self.assertIs(got, ok, said)
                self.assertIn(words, said)

    def test_a_run_without_its_end_is_not_seen(self):
        self.assertIn("no driver came to its end", driver.facts(judge.Record("/nonexistent")).words())


class Drivers(Running):
    def old(self, code, text=None, **fake):
        """Plays a driver with this code; (result, what was printed)."""
        folder = self.scenario(text or scenario(), **fake)
        put(folder / "old.py", HEAD + textwrap.dedent(code))
        return self.run_lab("--once")

    def test_a_driver_that_restarts_its_server(self):
        r, said = self.old('''
            check("a server runs", ctl("status")[1].startswith(f"lab old.driver: running pid "))
            pid = ctl("pid")[1]
            check("its number is that of a process", os.path.isdir(f"/proc/{pid}"))
            check("it stops", ctl("stop") == (0, ""))
            before = log()
            check("it is stopped", ctl("status") == (0, "lab old.driver: stopped") and ctl("pid") == (0, ""))
            open(f"{lab}/kiln/kiln.json", "a").write("\\n")
            open(f"{lab}/dinput8.dll", "a").write("changed by the driver")
            os.makedirs(f"{lab}/kiln/mods/strange", exist_ok=True)
            open(f"{lab}/kiln/mods/strange/kiln.mod.json", "w").write('{"id": "strange", "version": "1.0.0"}')
            code, words = ctl("start")
            check("it starts: " + words, code == 0 and " UP after " in words and "(pid " in words)
            check("the log of the start before is there as Kiln leaves it", log("kiln.prev.log") == before)
            check("it starts once only", "runs already" in ctl("start")[1])
            check("another word is refused", ctl("dance") == (2, ""))
            check("again in one word", ctl("restart")[0] == 0)
            open(f"{out}/picture.txt", "w").write("seen")
            print("RESULT 9 passed, 0 failed")
            ''')
        self.assertEqual(r["verdict"], "PASS", said)
        self.assertEqual(len(r["health"]["starts"]), 3)
        self.assertEqual(len(driver.checks((Path(r["evidence"]) / "driver-1.txt").read_text())), 9)
        self.assertIn("old.driver: ", said)
        self.assertEqual((Path(r["evidence"]) / "driver/picture.txt").read_text(), "seen")
        self.assertTrue((Path(r["evidence"]) / "boot-2/kiln.log").is_file())
        code, said = self.pipe("judge", r["evidence"])  # the evidence is enough to judge it again
        self.assertEqual(code, 0, said)

    def test_a_driver_that_starts_its_server_itself(self):
        r, said = self.old('''
            check("no server runs yet", ctl("status")[1] == "lab old.driver: stopped")
            open(f"{lab}/kiln/config/fake.json", "w").write('{"stamp": "Kiln 9.9"}')
            code, words = ctl("start")
            check("a wrong Kiln is noticed", code == 3 and "mix-up" in words)
            check("nothing of the engine is in its way", not [k for k in os.environ if k.startswith("PIPE_")])
            ''', scenario(start=False))
        self.assertEqual((r["verdict"], len(r["health"]["starts"])), ("INFRA", 1), said)  # whatever the driver says: it is not about Kiln
        self.assertIn("mix-up", r["message"])

    def test_what_failed_has_its_name(self):
        r, said = self.old('check("the gate opens", False); check("it stays", True); print("the end"); sys.exit(1)')
        self.assertEqual(r["verdict"], "FAIL", said)
        self.assertIn("the gate opens", r["message"])
        self.assertNotIn("it stays", r["message"])

    def test_try_has_nothing_to_go_on_from(self):
        self.scenario(scenario())
        code, said = self.pipe("try", "old.driver")
        self.assertEqual(code, 4)
        self.assertIn("pipe lab run old.driver", said)

    def test_a_driver_that_names_nothing_is_no_proof(self):
        r, said = self.old('print("all is well")')
        self.assertEqual(r["verdict"], "UNSURE", said)
        self.assertIn("names no facts", r["message"])

    def test_what_old_labs_had_beside_the_server(self):
        """Its prefix and Wine's output by the lab's name, the server found by its WINEPREFIX, and its exit code in a file as soon as it is dead."""
        r = self.old("""
            import signal
            name = os.environ["KILN_LAB_NAME"]
            beside = os.path.join(os.path.dirname(lab), name)
            pid = ctl("pid")[1]
            check("the prefix", os.path.isdir(beside + ".pfx") and f"WINEPREFIX={beside}.pfx".encode() in open(f"/proc/{pid}/environ", "rb").read().split(b"\\0"))
            check("the output", os.path.isfile(beside + ".wine.log"))
            code = f"{lab}/kiln/state/exit-code.txt"
            check("no code while it runs", not os.path.exists(code))
            os.symlink("elsewhere", code)  # a file that is opened first and filled then would fill that one; this one has to come whole, by a rename
            os.kill(int(pid), signal.SIGKILL)
            end = time.monotonic() + 5
            while not os.path.exists(code) and time.monotonic() < end: time.sleep(0.05)
            check("the code", not os.path.islink(code) and open(code).read() == "137\\n")
            check("a new start", ctl("start")[0] == 0 and not os.path.exists(code))
            """)
        self.assertEqual(r[0]["verdict"], "PASS", r[1])

    def test_a_server_that_died_while_the_last_of_it_is_cleared_away(self):
        """The exit code is there at once, Wine's own end takes longer. A driver that waited for the code finds no server any more, and `start` brings the next one."""
        for word in ("start", "restart", "stop"):
            with self.subTest(word), mock.patch.dict(os.environ, FAKE_CLEARS_S="1.5"):
                r, said = self.old(f"""
                    code = f"{{lab}}/kiln/state/exit-code.txt"
                    was = ctl("pid")[1]
                    os.kill(int(was), 9)
                    end = time.monotonic() + 5
                    while not os.path.exists(code) and time.monotonic() < end: time.sleep(0.01)
                    check("nothing runs", ctl("status")[1].endswith("stopped") and ctl("pid")[1] == "")
                    check("{word}", ctl("{word}")[0] == 0)
                    if "{word}" == "stop":
                        check("and a start", ctl("start")[0] == 0)
                    check("another server", ctl("pid")[1] not in ("", was) and not os.path.exists(code))
                    """)
                self.assertEqual(r["verdict"], "PASS", said)
                parts._remove(self.runs)

    def test_a_file_of_the_game_is_no_evidence(self):
        """A driver may take along what it likes; what comes from the game stays on this machine all the same."""
        r = self.old("""
            import shutil
            os.mkdir(f"{out}/deep")
            shutil.copy(f"{lab}/enshrouded_server.exe", f"{out}/deep/program.bin")
            open(f"{out}/mine.txt", "w").write("my own")
            check("it ran", True)
            """)
        evidence = Path(r[0]["evidence"])
        self.assertEqual(r[0]["verdict"], "PASS", r[1])
        self.assertEqual(sorted(p.name for p in (evidence / "driver").rglob("*") if p.is_file()), ["mine.txt"])
        self.assertIn("driver/deep/program.bin is a file of the game, which no evidence holds", r[1])

    def test_a_server_that_does_not_come_up(self):
        r, said = self.old('''
            ctl("stop")
            open(f"{lab}/kiln/config/fake.json", "w").write('{"die": ["start", 7]}')
            code, words = ctl("start")
            check("it says how", code == 1 and "exited during boot after" in words and "--- kiln.log tail ---" in words)
            check("nothing runs", ctl("status")[1].endswith("stopped"))
            os.remove(f"{lab}/kiln/config/fake.json")
            check("the next one does", ctl("start")[0] == 0)
            ''')
        self.assertEqual(r["verdict"], "PASS", said)

    def test_a_server_that_the_driver_kills(self):
        r, said = self.old('''
            os.kill(int(ctl("pid")[1]), 9)
            end = time.time() + 5
            while ctl("status")[1] != "lab old.driver: stopped" and time.time() < end: time.sleep(0.05)
            check("it is gone", ctl("status")[1] == "lab old.driver: stopped")
            check("and comes again", ctl("start")[0] == 0)
            ''')
        self.assertEqual(r["verdict"], "PASS", said)

    def test_a_server_that_ends_by_itself_behind_the_drivers_back(self):
        r, said = self.old('''
            check("a server runs", True)
            import socket
            os.kill(int(ctl("pid")[1]), 15)
            time.sleep(0.5)
            ''')
        self.assertIn(r["verdict"], ("UNSURE", "INFRA"), said)
        self.assertIn("ended by itself", r["message"])

    def test_a_server_that_crashed_and_the_driver_goes_on(self):
        """Neither `stop` nor `start` tells a driver that the server was not there any more. A driver that ends with 0 then proves nothing."""
        for word in ("stop", "start", "restart"):
            with self.subTest(word):
                r, said = self.old(f'''
                    os.kill(int(ctl("pid")[1]), 11)
                    end = time.time() + 5
                    while ctl("pid")[1] and time.time() < end: time.sleep(0.05)
                    check("it goes on", ctl("{word}")[0] == 0)
                    ''')
                self.assertEqual(r["verdict"], "UNSURE", said)
                self.assertIn("ended by itself with code -11 while the driver ran, so it crashed", r["message"])
                parts._remove(self.runs)

    def test_a_server_that_crashes_when_the_driver_stops_it(self):
        r, said = self.old('check("it stops", ctl("stop")[0] == 0)', exit=3)
        self.assertEqual(r["verdict"], "UNSURE", said)
        self.assertIn("ended with code 3 when it was asked to stop", r["message"])

    def test_a_driver_that_does_not_end(self):
        r, said = self.old('''
            check("something", True)
            subprocess.Popen(["sleep", "60"])
            time.sleep(60)
            ''', scenario(within=1.5))
        self.assertEqual(r["verdict"], "UNSURE", said)
        self.assertIn("did not end within 1.5 s", r["message"])

    def test_b_the_runner_is_killed(self):
        folder = self.scenario(scenario(within=19))
        put(folder / "old.py", HEAD + 'subprocess.Popen(["sleep", "61"]); check("it runs", True); time.sleep(60)')
        p, log = self.process("run", "--once")
        self.until(lambda: any("sleep" in x for x in self.left_behind()), "the driver")
        os.kill(p.pid, signal.SIGKILL)
        p.wait()
        self.until(lambda: self.left_behind() == [], "the end of all")
        self.lab(scenario(run=["true"]).replace("old.driver", "old.next"), "old.next", "--once")  # the next run takes the folder away

    def test_c_labbot_as_an_old_driver_uses_it(self):
        r, said = self.old('''
            sys.path.insert(0, "tools/labbot")
            import labbot
            bot = labbot.Lab(int(os.environ["KILN_LAB_PORT"]), name="old", timeout=5)
            check("the control channel answers", bot.status() is not None)
            bot.close()
            ''', scenario(mods=["lab-agent"]))
        self.assertEqual(r["verdict"], "PASS", said)


class Drive(Running):
    """`pipe lab drive`: what the callers of the old labs use."""

    def setUp(self):
        super().setUp()
        put(self.tmp / "deploy.sh", '#!/bin/sh\ncp -r "$2/." "$1"\nchmod -R u+w "$1/kiln"\necho deployed it\n', 0o755)
        self.out = self.tmp / "out"
        env = mock.patch.dict(os.environ, {"KILN_LAB_MACHINE": "m1"})
        env.start()
        self.addCleanup(env.stop)

    def drive(self, *args, code=None, deploy=True, **fake):
        if fake:
            put(self.tmp / "made/runtime/kiln/config/fake.json", json.dumps(fake))
        if code is not None:
            put(self.tmp / "old.py", HEAD + textwrap.dedent(code))
            args = (*args, "--driver", sys.executable, "-I", self.tmp / "old.py")
        exit, said = self.process_out("drive", "My_Lab", "--out", self.out, *(["--deploy", f"{self.tmp}/deploy.sh {{lab}} {self.tmp}/made/runtime"] if deploy else []), *args)
        return exit, said, json.loads((self.out / "drive.json").read_text()) if (self.out / "drive.json").is_file() else {}

    def process_out(self, *args):
        p, log = self.process(*map(str, args))
        code = p.wait(60)
        return code, log.read_text()

    def test_a_deployed_kiln_and_a_driver(self):
        exit, said, got = self.drive(code='''
            check("the lab has its name", ctl("status")[1].startswith("lab My_Lab: running pid "))
            print(ctl("restart")[1])
            open(f"{out}/of-the-driver.txt", "w").write("x")
            ''')
        self.assertEqual((exit, got["verdict"], got["driver"], got["up"], got["tried"]), (0, "PASS", 0, 2, 2), said)
        self.assertEqual(got["facts"], [dict(what="the lab has its name", ok=True)])
        self.assertRegex(said, r"(?m)^deployed it$")
        self.assertRegex(said, r"(?m)^m1 lab: My_Lab UP after [\d.]+s \(pid \d+\)$")
        self.assertRegex(said, r"(?m)^\d\d:\d\d:\d\d PASS the lab has its name$")
        for rel in ("kiln/logs/kiln.log", "kiln/logs/kiln.prev.log", "logs/enshrouded_server.log", "wine.log", "of-the-driver.txt"):
            self.assertTrue((self.out / rel).is_file(), rel)

    def test_a_driver_that_ends_with_1(self):
        exit, said, got = self.drive(code='check("this", False); sys.exit(1)')
        self.assertEqual((exit, got["verdict"], got["driver"], got["ran"], got["fault"]), (1, "FAIL", 1, True, None), said)

    def test_a_driver_without_facts(self):
        exit, said, got = self.drive(code='print("fine")')
        self.assertEqual((exit, got["verdict"], got["driver"]), (2, "UNSURE", 0), said)

    def test_the_words_of_the_log(self):
        for args, verdict, words in ((["--wait-log", "world .*open"], None, None), (["--wait-log", "mods: \\d+ loaded"], "PASS", "matched --wait-log /mods: \\d+ loaded/"),
                                     (["--wait-log", "never said", "--fail-log", "mods: \\d+ loaded"], "FAIL", "matched --fail-log /mods: \\d+ loaded/"),
                                     (["--wait-log", "never said", "--timeout", "0.5"], "FAIL", "timeout (0.5s) waiting for --wait-log /never said/")):
            if verdict:
                with self.subTest(args=args):
                    exit, said, got = self.drive(*args)
                    self.assertEqual(got["verdict"], verdict, said)
                    self.assertIn(f"m1 lab: {words}\n", said)
                    self.assertEqual((got["driver"], got["ran"]), (int(verdict == "FAIL"), False))

    def test_a_link_to_the_lab_while_it_is_there(self):
        link = self.tmp / "labs/t-lab"
        link.parent.mkdir()
        link.symlink_to("/nonexistent")  # what a killed one left
        exit, said, got = self.drive("--link", link, code=f'''
            check("its folder", os.path.realpath("{link}") == os.path.realpath(lab))
            check("its prefix", os.path.isfile("{link}.pfx/system.reg"))
            ''')
        self.assertEqual(exit, 0, said)
        self.assertEqual(list(link.parent.iterdir()), [])
        put(link / "somebody's", "x")
        self.assertIn("something else is there", self.drive("--link", link)[1])

    def test_the_caller_is_killed(self):
        put(self.tmp / "old.py", "import time\nprint('driving', flush=True)\ntime.sleep(60)\n")
        words = [sys.executable, "-I", str(PIPE / "lab"), "drive", "My_Lab", "--deploy", f"{self.tmp}/deploy.sh {{lab}} {self.tmp}/made/runtime", "--driver",
                 sys.executable, "-I", str(self.tmp / "old.py")]
        log = self.tmp / "said.txt"
        with open(log, "w") as f:
            caller = subprocess.Popen([sys.executable, "-c", "import subprocess, sys; subprocess.run(sys.argv[1:], stdin=subprocess.DEVNULL)", *words], stdout=f, stderr=f)
        self.until(lambda: "driving" in log.read_text(), "the driver")
        caller.kill()
        caller.wait()
        self.until(lambda: not self.left_behind(), "the end of all of it", 5)
        self.assertIn("whoever called it is gone", log.read_text())

    def test_only_a_start(self):
        exit, said, got = self.drive()
        self.assertEqual((exit, got["driver"], got["up"]), (0, 0, 1), said)
        self.assertRegex(said, r"m1 lab: My_Lab UP after ")

    def test_a_server_that_does_not_come_up(self):
        exit, said, got = self.drive(die=["start", 7])
        self.assertEqual((got["driver"], got["up"], got["tried"]), (None, 0, 1), said)
        self.assertRegex(said, r"m1 lab: My_Lab exited during boot after [\d.]+s\n--- ")
        self.assertNotEqual(exit, 0)

    def test_a_save_and_a_first_start_of_the_drivers_own(self):
        put(self.tmp / "save/3ad85aea", "a world")
        exit, said, got = self.drive("--save", self.tmp / "save", "--no-start", code='''
            check("the save is there", open(f"{lab}/savegame/3ad85aea").read() == "a world")
            check("it starts", ctl("start")[0] == 0)
            ''')
        self.assertEqual((exit, got["up"]), (0, 1), said)

    def test_a_deploy_that_fails(self):
        put(self.tmp / "deploy.sh", "#!/bin/sh\necho no compiler\nexit 5\n", 0o755)
        exit, said, got = self.drive()
        self.assertEqual((exit, got["verdict"], got["driver"]), (4, "BROKEN", None), said)
        self.assertIn("no compiler", said)
        self.assertIn("deploy.sh failed (rc=5)", said)

    def test_a_kiln_that_is_a_part(self):
        exit, said, got = self.drive(code='check("it runs", ctl("pid")[1] != "")', deploy=False)
        self.assertEqual((exit, got["verdict"]), (0, "PASS"), said)

    def test_what_cannot_be(self):
        for args, words in ((["--fail-log", "x"], "goes with --wait-log"), (["--save", "/nonexistent"], "no such folder"), (["--runtime", "r1"], "one of them")):
            with self.subTest(args=args):
                exit, said, _ = self.drive(*args)
                self.assertEqual(exit, 4, said)
                self.assertIn(words, said)


class Checked(World):
    def problems(self, text):
        folder = self.scenario(text)
        _, found = scenarios.load(folder, self.repo, scenarios.Known(self.repo, [self.repo / "labs"]))
        return [p.text for p in found if p.level == "wrong"], [p.text for p in found if p.level == "note"]

    def test_a_scenario_with_a_driver(self):
        wrong, notes = self.problems(scenario())
        self.assertEqual(wrong, [])
        self.assertTrue(any("a program of its own" in x for x in notes), notes)

    def test_no_verb_takes_the_name_of_another(self):
        def drive(lab):
            """Another one."""
        with self.assertRaisesRegex(ValueError, "two verbs are called drive"):
            verbs.verb()(drive)

    def test_what_cannot_go_together(self):
        self.assertIn("brings its own players", self.problems(scenario(mods=["lab-agent"]) + '[[player]]\nname = "A"\nkind = "bot"\n')[0][0])
        self.assertIn("the only verb", self.problems(scenario(more='[[step]]\ndo = "mark"\nname = "x"\n'))[0][0])
        self.assertIn("a list of texts", self.problems(scenario().replace('["python3", "{here}/old.py"]', '"old.py"'))[0][0])


class LabScript(unittest.TestCase):
    """tools/lab/lab.sh in a driver: whoever holds the server is asked, for this lab only."""

    def lab_sh(self, *words, **env):
        home = Path(self.enterContext(tempfile.TemporaryDirectory()))
        put(home / "ctl", '#!/bin/sh\necho "asked: $*"\nexit 7\n', 0o755)
        env = {k: v for k, v in os.environ.items() if not k.startswith("KILN_")} | {"KILN_LAB_ROOT": str(home), "KILN_LAB_CTL": str(home / "ctl"), "KILN_LAB_NAME": "mine"} | env
        p = subprocess.run([Path(__file__).resolve().parents[3] / "lab/lab.sh", *words], env=env, capture_output=True, text=True, timeout=20)
        return p.returncode, p.stdout + p.stderr

    def test_the_one_that_holds_the_server_is_asked(self):
        for word in ("start", "stop", "pid", "status"):
            self.assertEqual(self.lab_sh(word, "mine"), (7, f"asked: {word}\n"))

    def test_other_labs_and_words_are_as_ever(self):
        for words, env in ((("status", "other"), {}), (("rm", "mine"), {}), (("status", "mine"), {"KILN_LAB_CTL": ""})):
            code, said = self.lab_sh(*words, **env)
            self.assertNotIn("asked", said)
            self.assertIn(f"no lab '{words[1]}'", said)
            self.assertEqual(code, 1)


if __name__ == "__main__":
    unittest.main()
