# SPDX-License-Identifier: MIT
"""A kept server: what changed is seen at once, nothing of it is a result, and none is left when its caller is gone."""
import json
import os
from pathlib import Path
import shutil
import signal
import subprocess
import sys
import time
import unittest
from unittest import mock

import world
from lab import host, run, server, system
from world import HITS, plain, put

LAB = [sys.executable, "-I", str(world.PIPE / "lab")]
SEES = plain("mod.sees", mods=["probe"]).replace('expect = \'count("world.running") == 1\'', 'expect = \'lines("probe", "LAMP")[0].lit\'')


def cmdline(d):
    try:
        return (d / "cmdline").read_bytes().decode(errors="replace").split("\0")
    except OSError:
        return []


class Kept(world.Running):
    def tearDown(self):
        super().tearDown()
        self.assertEqual([p.name for p in self.runs.glob("try-*")], [])  # and nothing lies about

    def keep(self, id="combat.hits", *args, until="kept for", **popen):
        """`pipe lab try ID` as a process, once its server is up."""
        self.log = self.tmp / f"try-{time.monotonic_ns()}.txt"
        with open(self.log, "w") as f:
            p = subprocess.Popen([*LAB, "try", id, *args], cwd=self.repo, stdout=f, stderr=f, **{"stdin": subprocess.DEVNULL, **popen})
        self.addCleanup(lambda: p.poll() is None and (p.kill(), p.wait()))
        self.until(lambda: until in self.said() or p.poll() is not None, until)
        self.assertIn(until, self.said())
        return p

    def said(self):
        return self.log.read_text()

    def save(self, *pairs, file="scenario.toml", id="combat.hits"):
        """Changes a file as an editor does, and gives back what was said until it was seen."""
        path, before = self.repo / "labs" / id / file, len(self.said())
        text = path.read_text()
        for a, b in pairs:
            self.assertIn(a, text)
            text = text.replace(a, b)
        put(path.with_name("new~"), text)
        os.replace(path.with_name("new~"), path)
        self.until(lambda: " after the save" in self.said()[before:], "the change")
        return self.said()[before:]

    def ask(self, id, *words):
        r = subprocess.run([*LAB, "ask", id, *words], cwd=self.repo, capture_output=True, text=True, timeout=60)
        return r.returncode, r.stdout + r.stderr

    def end(self, p, id="combat.hits"):
        self.assertEqual(self.ask(id, "stop")[0], 5)
        self.assertEqual(p.wait(20), 5, self.said())
        self.assertIn("STOPPED: somebody asked it to end. no result", self.said())

    def boots(self):
        return sum(p.read_text().count("starting (pid") for p in self.runs.glob("try-*/lab-*/server/kiln/logs/kiln.log"))

    # ---- what a save shows ----
    def test_a_changed_step_is_seen_in_seconds(self):
        """Only the steps from the changed one on are played, on the same server; what the old one did is forgotten."""
        self.scenario(HITS)
        p = self.keep()
        self.assertIn("holds    three blows hit three times", self.said())
        began = time.monotonic()
        said = self.save(("times = 3", "times = 2"), ("count = 3", "count = 2"))
        self.assertLess(time.monotonic() - began, 5)
        self.assertIn("step 2 (swing): done", said)
        self.assertNotIn("step 1 (spawn)", said)
        self.assertIn("does NOT three blows hit three times: hits(dummy) is 2", said)
        self.assertIn("does NOT three blows were made: swings(A) is 2", said)
        said = self.save(("hits(dummy) == 3", "hits(dummy) == 2"), ("swings(A) == 3", "swings(A) == 2"))  # a question is asked again without a step
        self.assertNotIn("step", said)
        self.assertIn("holds    three blows hit three times", said)
        said = self.save(('as = "dummy"', 'as = "dummy"\nyaw = 90'))
        self.assertIn("step 1 (spawn): done", said)
        self.assertIn("holds    three blows hit three times", said)
        self.assertEqual(self.boots(), 1)
        said = self.save(("new  = true", 'new  = true\nconfig = { "kiln/config/fake.json" = { lose = 1 } }'))  # that one needs a new server
        self.assertIn("a server is up after", said)
        self.assertIn("does NOT three blows hit three times: hits(dummy) is 1", said)
        self.end(p)

    def test_a_mistake_is_told_and_the_server_stays(self):
        self.scenario(HITS)
        p = self.keep()
        path = self.repo / "labs/combat.hits/scenario.toml"
        good = path.read_text()
        for bad, want in ((good.replace("tims", "").replace("times = 3", "tims = 3"), "it has no field 'tims'"), (good[:-9], "is no TOML")):
            path.write_text(bad)
            self.until(lambda: want in self.said(), want)
        path.write_text(good.replace("times = 3", "times = 1").replace("count = 3", "count = 1"))
        self.until(lambda: "hits(dummy) is 1" in self.said(), "the repaired one")
        self.assertEqual(self.boots(), 1)
        self.end(p)

    def test_a_function_of_steps_py(self):
        text = HITS.replace("[[fact]]", '[[step]]\ndo = "look_round"\nas = "seen_there"\n[[fact]]\nid = "two rounds"\nexpect = "seen_there.rounds == 2"\n[[fact]]', 1)
        self.scenario(text, "def look_round(lab):\n    lab.settle(5)\n    return dict(rounds=1)\n")
        p = self.keep()
        self.assertIn("does NOT two rounds", self.said())
        said = self.save(("rounds=1", "rounds=2"), file="steps.py")
        self.assertIn("step 3 (look_round): done", said)
        self.assertNotIn("step 2", said)
        self.assertIn("holds    two rounds", said)
        said = self.save(("dict(rounds=2)", "[][1]"), file="steps.py")
        self.assertIn("step 3 (look_round): IndexError", said)
        said = self.save(("[][1]", "dict(rounds=2)"), file="steps.py")
        self.assertIn("holds    two rounds", said)
        self.assertEqual(self.boots(), 1)
        self.end(p)

    def test_a_changed_mod_is_loaded_again(self):
        self.scenario(SEES, mods=dict(probe='LAMP {"lit": false}\nDONE\n'))
        p = self.keep("mod.sees")
        self.assertIn("does NOT the world ran", self.said())
        said = self.save(("false", "true"), file="mods/probe/says.txt", id="mod.sees")
        self.assertIn("saved: probe: says.txt", said)
        self.assertIn("probe is loaded again", said)
        self.assertIn("holds    the world ran", said)
        self.assertEqual(self.boots(), 1)
        self.end(p, "mod.sees")

    def test_a_mod_that_is_not_taken_gets_a_new_server(self):
        self.scenario(SEES, mods=dict(probe='LAMP {"lit": false}\nDONE\n'), no_reload="refused: it needs another Kiln")
        p = self.keep("mod.sees")
        said = self.save(("false", "true"), file="mods/probe/says.txt", id="mod.sees")
        self.assertIn("the server did not take the new probe: refused: it needs another Kiln", said)
        self.assertIn("a server is up after", said)
        self.assertIn("holds    the world ran", said)
        self.end(p, "mod.sees")

    def test_steps_before_and_after_a_restart(self):
        text = HITS.replace("[[fact]]", '[[step]]\ndo = "restart"\n[[step]]\ndo = "mark"\nname = "later"\n[[fact]]', 1)
        self.scenario(text)
        p = self.keep()
        said = self.save(('name = "later"', 'name = "last"'))
        self.assertIn("step 4 (mark): done", said)
        self.assertNotIn("a server is up", said)
        said = self.save(("times = 3", "times = 2"), ("count = 3", "count = 2"))
        self.assertIn("step 2 lies before a restart of the server, so there is a new one", said)
        self.assertIn("hits(dummy) is 2", said)
        self.end(p)

    def test_a_server_that_ends(self):
        self.scenario(HITS, die=["swing", 5])
        p = self.keep()
        self.assertIn("the server is gone: the server ended by itself (code 5) while step 2 (swing)", self.said())
        code, said = self.ask("combat.hits", "swings(A)")
        self.assertEqual((code, "no server is up" in said), (3, True), said)
        said = self.save(('\\"swing\\"', '\\"destroy\\"'))
        self.assertIn("holds    three blows hit three times", said)
        self.end(p)

    # ---- asking ----
    def test_ask(self):
        self.scenario(HITS)
        self.assertEqual(self.ask("combat.hits", "swings(A)")[0], 3)
        self.assertIn("no server is kept for combat.hits: start `pipe lab try combat.hits` first", self.ask("combat.hits", "swings(A)")[1])
        p = self.keep()
        for words, want, code in (
                (["swings(A)"], "swings(A) is 3", 5), (["hits(dummy)", "==", "3"], "hits(dummy) == 3 is true", 5),
                (["swing", "who=A", "at=dummy", "times=2", 'until={ event = "swing.done", count = 2, within_s = 5 }'], "hit.done (2 times): ", 5),
                (["hits(dummy)"], "hits(dummy) is 5", 5), (["spawn", "template=Animal_Test_Dummy", "at=[1, 2, 3]", "as=other"], "step 3 (spawn): done", 5),
                (["other.at"], "other.at is [1, 2, 3]", 5), (["swing", "who=A", "at=dumy"], "nothing is called 'dumy'; did you mean 'dummy'", 4),
                (["swings(B)"], "'B'", 4), (["swing", "A"], "a step is a verb and its fields", 4), (["facts"], "does NOT three blows hit three times: hits(dummy) is 5", 5),
                (["again"], "holds    three blows hit three times", 5)):
            with self.subTest(words):
                got, said = self.ask("combat.hits", *words)
                self.assertEqual((got, want in said), (code, True), said)
                self.assertTrue(said.rstrip().endswith("no result: only `pipe lab run` gives one"), said)
        self.assertEqual(self.boots(), 1)
        self.assertIn("a server is up after", self.ask("combat.hits", "fresh")[1])
        self.assertIn("there is a `pipe lab try combat.hits` on this machine already", self.pipe("try", "combat.hits")[1])
        self.end(p)

    def test_words_on_its_input(self):
        self.scenario(HITS)
        p = self.keep(stdin=subprocess.PIPE)
        p.stdin.write(b"swings(A)\n")
        p.stdin.flush()
        self.until(lambda: "swings(A) is 3" in self.said(), "the answer")
        p.stdin.close()
        self.assertEqual(p.wait(20), 5)
        self.assertIn("STOPPED: its input was closed, so whoever called it is gone", self.said())

    # ---- never a result ----
    def test_nothing_of_it_is_a_result(self):
        self.scenario(HITS)
        p = self.keep()
        self.save(("times = 3", "times = 1"), ("count = 3", "count = 1"))
        there = [f for home in self.runs.glob("try-*") for f in home.rglob("*") if f.name in ("record.json", "result.json")]
        self.assertEqual(there, [])
        for folder in [*self.runs.glob("try-*"), *self.runs.glob("try-*/seen-*")]:
            code, said = self.pipe("judge", folder)
            self.assertEqual((code, "holds no evidence of a run" in said), (4, True), said)
        for name in ("PIPE_REPORT", "PIPE_PARTS"):
            with mock.patch.dict(os.environ, {name: str(self.tmp / "part")}):
                for words in (("try", "combat.hits"), ("ask", "combat.hits", "swings(A)")):
                    code, said = self.pipe(*words)
                    self.assertEqual((code, "a step of the engine takes pipe lab run" in said), (4, True), said)
        self.end(p)

    # ---- it ends ----
    def test_its_time(self):
        self.scenario(HITS)
        p = self.keep("combat.hits", "--minutes", "0.05")
        self.assertEqual(p.wait(20), 5)
        self.assertIn("STOPPED: its 0.05 minutes are over", self.said())
        for minutes in ("61", "0"):
            code, said = self.pipe("try", "combat.hits", "--minutes", minutes)
            self.assertEqual((code, "at most 60" in said), (4, True), said)

    def test_one_that_hangs(self):
        """A loop in steps.py that never ends, or Ctrl-Z: nobody looks at the clock any more, but the keeper does, and ends the server and the one that hangs."""
        self.scenario(HITS)
        p = self.keep("combat.hits", "--minutes", "2")
        specs = [json.loads(c[3]) for d in Path("/proc").glob("[0-9]*") if (c := cmdline(d)) and c[2:3] == [str(server.KEEPER)] and f"PPid:\t{p.pid}\n" in (d / "status").read_text()]
        self.assertEqual([0 < x["limit_s"] <= 120 for x in specs], [True])
        self.end(p)
        keeper = self.tmp / "keeper.py"
        put(keeper, server.KEEPER.read_text().replace("LATE_S = 30.0", "LATE_S = 0.5"))
        for how in ("while True: pass", "os.kill(os.getpid(), signal.SIGSTOP)", "k._line(20); k._over({}); time.sleep(2); print('goes on')"):
            with self.subTest(how=how):
                p = subprocess.Popen([sys.executable, "-c", f"""import os, signal, sys, time; sys.path.insert(0, {str(world.PIPE)!r})
from lab import server; server.KEEPER = {str(keeper)!r}
k = server.Keeper(["sleep", "100"], "/", None, os.devnull, limit_s=0.5); print(k.pid, flush=True)
{how}"""], stdout=subprocess.PIPE, text=True)
                self.addCleanup(lambda p=p: p.poll() is None and p.kill())
                held = int(p.stdout.readline())
                hears = "goes on" in how
                self.assertEqual(p.wait(10), 0 if hears else -signal.SIGKILL)
                with p.stdout:
                    self.assertEqual(p.stdout.read(), "goes on\n" if hears else "")
                self.assertFalse(Path(f"/proc/{held}").exists())

    def test_its_caller_is_gone(self):
        """The shell of an agent that dies: its children get another parent, and no signal."""
        self.scenario(HITS)
        self.log = self.tmp / "said.txt"
        caller = subprocess.Popen([sys.executable, "-c", f"import subprocess, sys, time\np = subprocess.Popen({[*LAB, 'try', 'combat.hits']!r}, stdin=subprocess.DEVNULL, "
                                   f"stdout=open({str(self.log)!r}, 'w'), stderr=subprocess.STDOUT, start_new_session=True)\nprint(p.pid, flush=True)\ntime.sleep(100)"],
                                  cwd=self.repo, stdout=subprocess.PIPE, text=True)
        self.addCleanup(caller.stdout.close)
        pid = int(caller.stdout.readline())
        self.until(lambda: "kept for" in self.said(), "the server")
        caller.kill()
        caller.wait()
        self.until(lambda: not Path(f"/proc/{pid}").exists(), "its end")
        self.assertIn("STOPPED: whoever called it is gone", self.said())

    def test_a_killed_one_leaves_no_server_and_the_next_run_tidies(self):
        self.scenario(HITS)
        p = self.keep()
        p.kill()
        p.wait()
        self.until(lambda: self.left_behind() == [], "the server's end")
        self.assertEqual(len(list(self.runs.glob("try-*"))), 1)
        self.assertEqual(self.run_lab()[0]["verdict"], "PASS")
        self.assertEqual(list(self.runs.glob("try-*")), [])
        self.assertIn("no server is kept for combat.hits", self.ask("combat.hits", "swings(A)")[1])

    def test_a_folder_that_another_sweep_takes_at_its_birth(self):
        """Between the making of its .held and the lock on it the folder looks like that of a killed one."""
        home, real, taken = self.runs / "try-new", system.lock, []
        home.mkdir(parents=True)

        def lock(f, *args, **how):
            if not taken:
                taken.append(shutil.rmtree(home))
            return real(f, *args, **how)
        with mock.patch.object(system, "lock", lock):
            run.sweep(self.runs, home)
        self.assertTrue((home / ".held").is_file())
        with open(home / ".held", "a") as f:
            self.assertFalse(system.lock(f))
        run._held.pop().close()
        shutil.rmtree(home)

    def test_ctrl_c(self):
        self.scenario(HITS)
        p = self.keep()
        p.send_signal(signal.SIGINT)
        self.assertEqual(p.wait(20), 5, self.said())
        self.assertIn("STOPPED: somebody stopped it", self.said())

    def test_it_makes_room_for_a_run(self):
        """All places are taken: a run that has none waits for a while, then the kept server goes. A run that has one goes on with that."""
        self.scenario(HITS)
        room = server.Room(self.runs / ".room", slots=1)
        with room.slot(print, lambda: False):
            other = server.Room(self.runs / ".room", slots=1)
            other.mine = 1
            with self.assertRaises(server.Machine):
                with other.slot(lambda text: None, lambda: False, seconds=0.5):
                    pass
            self.assertFalse(room.wanted(0))
            other.mine, wanted = 0, []
            with self.assertRaises(server.Machine):
                with other.slot(lambda text: None, lambda: wanted.append((room.wanted(0), room.wanted(60))), seconds=0.5):
                    pass
            self.assertEqual(wanted[-1], (True, False))
            put(self.runs / ".room/waiting-1-dead", "")
            self.assertFalse(room.wanted(0))  # its runner is gone
        code = f"import sys; sys.path.insert(0, {str(world.PIPE)!r}); from lab import host, cli; host.WAITS_S = 0.5; sys.exit(cli.main(['try', 'combat.hits']))"
        self.log = self.tmp / "said.txt"
        with open(self.log, "w") as f:
            p = subprocess.Popen([sys.executable, "-c", code], cwd=self.repo, stdin=subprocess.DEVNULL, stdout=f, stderr=f, env={**os.environ, "PIPE_CORES": "3"})
        self.until(lambda: "kept for" in self.said(), "the server")
        with mock.patch.dict(os.environ, PIPE_CORES="3"):
            self.assertEqual(self.run_lab()[0]["verdict"], "PASS")
        self.assertEqual(p.wait(20), 5)
        self.assertIn("STOPPED: a run waits for this place on the machine", self.said())

    # ---- on another machine ----
    def test_through_another_machine(self):
        """Here somebody writes, there the server stands: here is a folder of its own with the same repository, and a shell between them as ssh is one."""
        self.scenario(HITS)
        there = self.tmp / "there"
        shutil.copytree(self.repo, there)
        far = put(self.tmp / "far.sh", f"#!/bin/sh\ncd {there} && PIPE_RUNS={self.runs}/far exec {' '.join(LAB)} try combat.hits --fed\n", 0o755)
        p = self.keep("combat.hits", "--through", f"sh {far}")
        self.assertIn("holds    three blows hit three times", self.said())
        began = time.monotonic()
        said = self.save(("times = 3", "times = 2"), ("count = 3", "count = 2"))
        self.assertLess(time.monotonic() - began, 5)
        self.assertIn("hits(dummy) is 2", said)
        self.assertEqual((there / "labs/combat.hits/scenario.toml").read_text(), (self.repo / "labs/combat.hits/scenario.toml").read_text())
        self.assertIn("swings(A) is 2", self.ask("combat.hits", "swings(A)")[1])
        p.kill()  # not a word to the other side: its input just ends
        p.wait()
        self.until(lambda: self.left_behind() == [], "the end over there")
        self.assertEqual(list((self.runs / "far").glob("try-*")), [])

    def test_only_lab_files_come_over(self):
        home = self.tmp / "labs-there"
        home.mkdir()
        host.take_file(dict(home=0, file="a/b.txt", data="eA=="), [home])
        self.assertEqual((home / "a/b.txt").read_text(), "x")
        host.take_file(dict(home=0, file="a/b.txt", data=None), [home])
        self.assertFalse((home / "a/b.txt").exists())
        with self.assertRaises(world.play.Broken):
            host.take_file(dict(home=0, file="../out.txt", data="eA=="), [home])
        self.assertFalse((self.tmp / "out.txt").exists())


if __name__ == "__main__":
    unittest.main()
