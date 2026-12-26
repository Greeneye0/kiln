# SPDX-License-Identifier: MIT
"""system.py and keeper_win.py. What Windows itself does in them (ctypes) is not tried here: only a run on Windows shows that. Here is the rest: locks, output,
the keeper's own rules with a program of this machine in the place of the job object, and a whole scenario without Wine and without a prefix."""
import json
import os
from pathlib import Path
import signal
import subprocess
import sys
import tempfile
import threading
import time
import unittest
from unittest import mock

HERE = Path(__file__).resolve().parent
sys.path[:0] = [str(HERE.parents[1]), str(HERE)]
import world  # noqa: E402
from lab import run as runner, system  # noqa: E402
from lab.play import Broken  # noqa: E402

LOCKS = "import sys; sys.path.insert(0, sys.argv[1]); from lab import system; f = open(sys.argv[2], 'a'); print(system.lock(f, shared=sys.argv[3] == 'shared'), flush=True); sys.stdin.read()"

# keeper_win.main with a process of this machine instead of the job object. `heeds`: a stop ends it, else only a kill does
STAND_IN = """
import json, signal, subprocess, sys
sys.path.insert(0, sys.argv[1])
from lab import keeper_win
keeper_win.STUCK_S = 1.0
class Begin:
    def __init__(self, spec):
        if spec["cmd"][0] == "nothing":
            raise FileNotFoundError(2, "there is no such program")
        self.p, self.spec = subprocess.Popen(spec["cmd"], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL), spec  # its output would hold ours open
        self.pid = self.p.pid
    def code(self):
        return self.p.poll()
    def stop(self):
        self.p.send_signal(signal.SIGTERM)
    def kill(self):
        if not self.spec.get("stuck"):
            self.p.kill()
    def alive(self):
        return int(self.p.poll() is None)
    def use(self):
        return 1.5, 42
keeper_win.main(json.loads(sys.argv[2]), Begin)
"""


# As near to an import on Windows as Linux comes: without the modules and signals that it does not have
IMPORTS = """
import argparse, ast, concurrent.futures, contextlib, ctypes.wintypes, fnmatch, getpass, glob, http.client, inspect, json, os, pathlib, queue, random, runpy, secrets, select
import shlex, shutil, signal, socket, struct, subprocess, sys, tarfile, tempfile, textwrap, tomllib, traceback, types, urllib.request, uuid, zipfile
sys.modules.update(dict.fromkeys(("fcntl", "grp", "pwd", "resource", "termios"), None), msvcrt=types.ModuleType("msvcrt"))
for name in ("SIGHUP", "SIGKILL", "SIGTTIN"):
    delattr(signal, name)
os.environ["USERNAME"], os.name = "a user", "nt"
sys.path.insert(0, sys.argv[1])
from lab import system
os.name = "posix"  # pathlib looks at it again for every path
from lab import cli, keeper_win
print(cli.system.WINDOWS)
"""


NAMES = """
import sys
sys.path.insert(0, sys.argv[1])
from lab import scenario
known = scenario.Known(sys.argv[2], [])
print(ascii(known.files), ascii(known.grep("lab.*", places=["."])))
"""


class Imports(unittest.TestCase):
    def test_nothing_that_only_linux_has(self):
        r = subprocess.run([sys.executable, "-I", "-c", IMPORTS, str(HERE.parents[1])], capture_output=True, text=True, timeout=30)
        self.assertEqual((r.returncode, r.stdout), (0, "True\n"), r.stderr)


class Names(unittest.TestCase):
    def test_a_name_that_the_systems_own_letters_do_not_have(self):
        """Windows reads what git says as cp1252 unless it is told otherwise; here a system that only knows ASCII stands in for it."""
        repo = Path(self.enterContext(tempfile.TemporaryDirectory()))
        (repo / "\u0141 \u00c1.txt").write_text("lab.\u0141\n", "utf-8")
        for words in (["init", "-q"], ["add", "."]):
            subprocess.run(["git", "-C", str(repo), *words], check=True)
        r = subprocess.run([sys.executable, "-X", "utf8=0", "-c", NAMES, str(HERE.parents[1]), str(repo)], capture_output=True, text=True, timeout=30,
                           env={**os.environ, "LC_ALL": "C", "PYTHONCOERCECLOCALE": "0"})
        self.assertEqual((r.returncode, r.stdout), (0, r"['\u0141 \xc1.txt'] ['lab.\u0141']" + "\n"), r.stderr)


class Locks(unittest.TestCase):
    def setUp(self):
        self.tmp = Path(self.enterContext(tempfile.TemporaryDirectory()))
        self.file = self.tmp / "lock"

    def held(self, how):
        p = subprocess.Popen([sys.executable, "-c", LOCKS, str(HERE.parents[1]), str(self.file), how], stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True)
        self.addCleanup(lambda: (p.kill(), p.communicate()))
        self.assertEqual(p.stdout.readline(), "True\n")
        return p

    def mine(self, shared=False):
        with open(self.file, "a") as f:
            return system.lock(f, shared)

    def test_one_has_it_until_its_process_is_gone(self):
        p = self.held("alone")
        self.assertEqual((self.mine(), self.mine(shared=True)), (False, False))
        p.kill()
        p.wait()
        self.assertTrue(self.mine())

    def test_several_read_and_nobody_writes_meanwhile(self):
        self.held("shared")
        self.held("shared")
        self.assertEqual((self.mine(shared=True), self.mine()), (True, False))


class Files(unittest.TestCase):
    def setUp(self):
        self.tmp = Path(self.enterContext(tempfile.TemporaryDirectory()))

    def test_a_folder_of_links_goes_and_the_part_stays_read_only(self):
        part, lab = self.tmp / "part", self.tmp / "lab"
        (lab / "deep").mkdir(parents=True)
        part.write_text("x")
        part.chmod(0o444)
        os.link(part, lab / "deep/file")
        (lab / "deep").chmod(0o555)
        system.remove(lab)
        self.assertFalse(lab.exists())
        self.assertEqual((part.read_text(), part.stat().st_mode & 0o777), ("x", 0o444))

    def test_what_is_gone_already_is_no_mistake(self):
        system.unlink(self.tmp / "nothing")
        system.remove(self.tmp / "nothing")


class Output(unittest.TestCase):
    """Both ways to read a program's output keep the same promise. The thread is what Windows gets; it works here too."""

    def both(self, script):
        for windows in (False, True):
            with self.subTest(windows=windows), subprocess.Popen(["sh", "-c", script], stdout=subprocess.PIPE) as p, mock.patch.object(system, "WINDOWS", windows):
                yield system.Pipe(p.stdout)

    def test_nothing_yet_then_text_then_the_end(self):
        for pipe in self.both("sleep 0.4; echo hello; sleep 0.2"):
            self.assertIsNone(pipe.read(0.05))
            self.assertIsNone(pipe.read(0))
            self.assertEqual(pipe.read(10), b"hello\n")
            self.assertEqual(pipe.read(10), b"")


class KeeperOfWindows(unittest.TestCase):
    def begin(self, cmd, **spec):
        p = subprocess.Popen([sys.executable, "-c", STAND_IN, str(HERE.parents[1]), json.dumps(dict(cmd=cmd, **spec))], stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True)
        self.addCleanup(lambda: (p.kill(), p.wait(), p.stdin.close(), p.stdout.close()))   # communicate() wants an input that is still open
        return p, json.loads(p.stdout.readline())

    def end(self, p):
        late = threading.Timer(15, p.kill)
        late.start()
        self.addCleanup(late.cancel)
        line = p.stdout.readline()
        self.assertTrue(line, "it did not end within 15 s")
        got = json.loads(line)
        self.assertEqual(p.wait(10), 0)
        return got

    def shell(self, script, **spec):
        p, first = self.begin(["sh", "-c", script], **spec)
        self.addCleanup(self.gone, first["pid"])
        return p, first["pid"]

    @staticmethod
    def gone(pid):
        try:
            os.kill(pid, signal.SIGKILL)
        except ProcessLookupError:
            pass

    def test_it_ends_by_itself(self):
        p, _ = self.shell("exit 7")
        self.assertEqual(self.end(p), dict(ended=7, how="itself", cpu_s=1.5, peak_mb=42, left=0, stuck=[]))

    def test_a_stop_lets_it_save(self):
        p, _ = self.shell(f"trap 'touch {self.enterContext(tempfile.TemporaryDirectory())}/saved; exit 0' TERM; while :; do sleep 0.05; done", grace_s=10)
        time.sleep(0.3)
        p.stdin.write("stop\n")
        p.stdin.flush()
        got = self.end(p)
        self.assertEqual((got["ended"], got["how"]), (0, "stop"))

    def test_one_that_does_not_heed_a_stop_is_killed_after_the_grace(self):
        p, _ = self.shell("trap '' TERM; while :; do sleep 0.05; done", grace_s=0.5)
        time.sleep(0.3)
        began = time.monotonic()
        p.stdin.write("stop\n")
        p.stdin.flush()
        self.assertEqual(self.end(p)["how"], "forced")
        self.assertGreater(time.monotonic() - began, 0.4)

    def test_the_end_of_its_input_is_a_kill(self):
        p, pid = self.shell("while :; do sleep 0.05; done")
        p.stdin.close()
        self.assertEqual(self.end(p)["how"], "kill")
        self.assertRaises(ProcessLookupError, os.kill, pid, 0)

    def test_what_cannot_be_ended_is_said(self):
        p, _ = self.shell("while :; do sleep 0.05; done", stuck=True)
        p.stdin.write("kill\n")
        p.stdin.flush()
        got = self.end(p)
        self.assertEqual((got["ended"], got["stuck"], got["left"]), (None, ["the server"], 1))

    def test_one_that_does_not_start(self):
        p, first = self.begin(["nothing"])
        self.assertEqual((first["ended"], first["how"]), (None, "not started"))
        self.assertIn("no such program", first["why"])

    def test_its_lines_are_those_of_keeper(self):
        """The runner reads both keepers with the same code: the same names in every line."""
        out = Path(self.enterContext(tempfile.TemporaryDirectory())) / "out"
        spec = dict(cmd=["sh", "-c", "exit 3"], cwd=str(out.parent), out=str(out), after=None, grace_s=1, boss=os.getpid())
        r = subprocess.run([sys.executable, "-I", str(HERE.parent / "keeper.py"), json.dumps(spec)], stdin=subprocess.PIPE, capture_output=True, text=True, timeout=20)
        theirs = [json.loads(line) for line in r.stdout.splitlines()]
        p, first = self.begin(["sh", "-c", "exit 3"])
        self.assertEqual([sorted(x) for x in theirs], [sorted(first), sorted(self.end(p))])


class WithoutWine(world.Running):
    """The same scenario and the same verdicts with the game alone, as on Windows; the rest of the run is this machine's own way."""

    def play(self, text, **fake):
        setup, known, found = self.setup_of(self.scenario(text, **fake))
        setup.chosen = {}
        with mock.patch.object(system, "WINDOWS", True):
            setup.choose_machine()
        setup.choose("runtime")
        _, (r,) = runner.run_all(found, setup, known, once=True)
        return r

    def test_a_scenario(self):
        r = self.play(world.HITS)
        self.assertEqual((r["verdict"], set(r["parts"])), ("PASS", {"game", "runtime", "labmods/lab-agent"}), r["message"])

    def test_a_red_one(self):
        r = self.play(world.SHORT, lose=1)
        self.assertEqual(r["verdict"], "FAIL", r["message"])

    def test_a_server_that_is_gone(self):
        self.assertEqual(self.play(world.HITS, killed="swing")["verdict"], "INFRA")

    def test_wine_cannot_be_asked_for(self):
        setup, _, _ = self.setup_of(self.scenario(world.HITS))
        with mock.patch.object(system, "WINDOWS", True), self.assertRaisesRegex(Broken, "without Wine"):
            setup.choose_machine(wine="fake-1")

    def test_what_is_for_linux_alone_says_so(self):
        for words in (["try", "combat.hits"], ["ask", "combat.hits", "facts"], ["drive", "x", "--no-start"]):
            with self.subTest(words=words), mock.patch.object(system, "WINDOWS", True):
                code, said = self.pipe(*words)
                self.assertEqual(code, 4, said)
                self.assertIn("is for Linux", said)


if __name__ == "__main__":
    unittest.main()
