# SPDX-License-Identifier: MIT
"""One planted fault after another, and the verdict each must give. PIPE_SCOPES=none runs the same without systemd."""
import os
import shutil
import signal
import subprocess
import sys
import time
import unittest

from tests.made_up import PIPE, STEPS, SmallBuild, alive, events


class Faults(SmallBuild):
    def run_one(self, want, *args, **env):
        r = self.pipe("run", "x", *args, want=want, **env)
        return self.result("x"), r.stdout

    def test_a_forgotten_input(self):
        self.pipe("run", "prog", want=0)
        self.steps(STEPS.replace(', "src/*.h"', ""))
        r = self.pipe("run", "prog", want=4)
        res = self.result("prog")
        self.assertEqual(("BROKEN", ["FAIL", "PASS"]), (res["verdict"], [t["verdict"] for t in res["tries"]]))
        self.assertIn("an input is missing in src", r.stdout)
        if "does not note reads" not in r.stdout:
            self.assertIn("It reads: src/word.h", r.stdout)

    def test_a_crash(self):
        self.one("kill -SEGV $$")
        res, out = self.run_one(1)
        self.assertEqual(("FAIL", None), (res["verdict"], res["exit"]))
        self.assertIn("crashed: signal 11 (Segmentation fault)", out)

    def test_a_hang(self):
        self.one('sleep 300 & echo $! >"$PIPE_OUT/pid"; sleep 300', 'limit_s = 0.5\nout = ["pid"]')
        res, out = self.run_one(1)
        self.assertIn("ran longer than its limit_s = 0.5 and was ended", res["findings"][0]["message"])
        self.assertLess(res["wall_s"], 5)
        self.assertFalse(alive(self.pid_in(res)))

    def test_time_in_which_it_stood_still_does_not_count(self):
        """A step that somebody freezes (on a PC: while its owner plays) and lets go again. It and its watcher stand still together."""
        said = f"{self.home}/pids"
        self.one(f'echo "$$ $PPID" >{said}.new; mv {said}.new {said}; for i in $(seq 15); do sleep 0.1; done', "limit_s = 4")
        run = subprocess.Popen([sys.executable, f"{PIPE}/pipe", "run", "x"], cwd=self.repo, env=self.env(), text=True, stdout=subprocess.PIPE,
                               stderr=subprocess.STDOUT)
        while not os.path.exists(said) and run.poll() is None:
            time.sleep(0.02)
        with open(said, encoding="ascii") as f:
            pids = [int(x) for x in f.read().split()]
        for sig, wait in ((signal.SIGSTOP, 5), (signal.SIGCONT, 0)):
            for p in reversed(pids):
                os.kill(p, sig)
            time.sleep(wait)
        out = run.communicate(timeout=50)[0]
        self.assertEqual(0, run.returncode, out)
        self.assertEqual([], self.result("x")["tries"], "it was never red")
        self.assertLess(self.result("x")["wall_s"], 4)

    def pid_in(self, res):
        sha = next(o["sha256"] for o in res["outputs"] if o["path"] == "pid")
        with open(f"{self.store}/blob/{sha[:2]}/{sha}", encoding="ascii") as f:
            return int(f.read())

    # Grows slowly enough for the step's watcher. A kill by the kernel counts for the whole machine, and other people's jobs on a
    # shared one may take it for their own: that way is only tried with PIPE_TEST_KERNEL=1.
    EAT = "exec python3 -c 'import time; x = []; [(x.append(bytearray(10 << 20)), time.sleep(0.02)) for _ in range(%d)]; time.sleep(0.4); print(len(x))'"

    def test_too_much_memory(self):
        self.one(self.EAT % 40, "ram_gb = 0.1")
        res, out = self.run_one(3)
        self.assertEqual(("INFRA", 2), (res["verdict"], len(res["tries"])))
        self.assertIn("used more than its ram_gb", res["findings"][0]["message"])
        self.assertEqual([0.1, 0.15, 0.225], [e["ram_gb"] for e in events(self) if e["ev"] == "start"])

    @unittest.skipUnless(os.environ.get("PIPE_TEST_KERNEL") == "1", "makes the kernel kill for memory; PIPE_TEST_KERNEL=1 on a machine of your own")
    def test_memory_that_grows_at_once(self):
        self.one("exec python3 -c 'x = bytearray(900 << 20); print(len(x))'", "ram_gb = 0.1")
        res, _ = self.run_one(3)
        self.assertIn("used more than its ram_gb", res["findings"][0]["message"])

    def test_memory_that_is_enough_the_second_time(self):
        self.one(self.EAT % 13, "ram_gb = 0.1")
        res, out = self.run_one(0)
        self.assertEqual(["INFRA"], [t["verdict"] for t in res["tries"]])
        self.assertIn("needed another try: x (used more than its ram_gb = 0.1; again with 0.15 GB)", out)
        self.assertGreater(res["peak_mb"], 100)

    def test_a_full_disk(self):
        root = [] if os.geteuid() == 0 else ["sudo", "-n"]
        if not shutil.which("unshare") or subprocess.run([*root, "unshare", "-m", "true"], capture_output=True).returncode:
            self.skipTest("needs root for a small disk of its own")
        self.one('head -c 60000000 /dev/zero >"$TMPDIR/big"', "")
        small = f"{self.home}/small"
        os.makedirs(small)
        who = ["setpriv", f"--reuid={os.getuid()}", f"--regid={os.getgid()}", "--clear-groups"]
        env = self.env(PIPE_RUNS=f"{small}/runs", XDG_RUNTIME_DIR=os.environ.get("XDG_RUNTIME_DIR", f"/run/user/{os.getuid()}"))
        r = subprocess.run([*root, "unshare", "-m", "sh", "-c", 'mount -t tmpfs -o size=40m,mode=777 none "$0" && exec "$@"', small, *who,
                            "env", *[f"{k}={v}" for k, v in env.items()], "sh", "-c", f'"$0" "$1" run x; rc=$?; cp -r "{small}/runs" "{self.home}/kept"; exit $rc',
                            sys.executable, f"{PIPE}/pipe"], cwd=self.repo, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, timeout=60)
        self.assertEqual(3, r.returncode, r.stdout)
        self.assertIn("the disk ran full while it ran", r.stdout)

    def test_a_damaged_blob(self):
        self.pipe("run", "prog", want=0)
        o = self.result("prog")["outputs"][0]
        blob = f"{self.store}/blob/{o['sha256'][:2]}/{o['sha256']}"
        os.chmod(blob, 0o644)
        with open(blob, "r+b") as f:
            f.seek(100)
            f.write(b"\xff\xff\xff")
        self.assertRegex(self.pipe("plan", "prog", want=0).stdout, "run   prog .* an output of it is gone from the store or damaged")
        r = self.pipe("run", "prog", want=0)
        self.assertIn("ALARM: the blob " + o["sha256"], r.stdout)
        self.assertIsNone(self.result("prog")["reused_from"])
        self.assertEqual(o, self.result("prog")["outputs"][0])

    def test_red_then_green_names_what_was_red(self):
        self.one(f"""mkdir {self.home}/seen 2>/dev/null || exit 0
                     echo '{{"message":"not equal","findings":[{{"test":"A.b","file":"a.cs","line":8,"message":"not equal"}}]}}' >"$PIPE_REPORT"; exit 1""")
        res, out = self.run_one(2)
        self.assertEqual("UNSURE", res["verdict"])
        self.assertEqual(["red, then green with the same inputs. First: A.b: not equal", "not equal"], [f["message"] for f in res["findings"]])
        self.assertEqual({"test": "A.b", "file": "a.cs", "line": 8, "message": "not equal"}, res["findings"][1])
        self.assertIn("First: A.b: not equal", out)

    def test_red_then_green_is_unsure_until_a_person_decides(self):
        state = f"{self.home}/once"
        self.one(f'[ -e {state} ] || {{ touch {state}; echo first; exit 1; }}; echo later', 'out = []',
                 more='[step.after]\nrun = "run/says.sh 42"\nwhy = "after"\nkind = "check"\ndeps = ["x", "prog"]\n')
        r = self.pipe("run", "after", want=2)
        res = self.result("x")
        self.assertEqual(("UNSURE", ["FAIL", "PASS"]), (res["verdict"], [t["verdict"] for t in res["tries"]]))
        self.assertRegex(r.stdout, "UNSURE  1 of 4 ")
        self.assertIn('decide: pipe accept x --reason "…"', r.stdout)
        self.assertRegex(self.pipe("log", "x", want=0).stdout, r"(?s)try 1 of 3: FAIL.*first.*try 2 of 3: PASS.*later.*try 3 of 3: UNSURE")
        self.assertIn("only UNSURE can be accepted", self.pipe("accept", "prog", "--reason", "x", want=4).stdout)
        run = self.newest_run()
        self.pipe("accept", "x", "--reason", "seen before", "--by", "somebody", want=0)
        r = self.pipe("run", "after", want=0)
        self.assertEqual(run, self.newest_run(), "it goes on with the same run")
        self.assertIn("accepted  x: seen before (somebody)", r.stdout)
        self.assertEqual("PASS", self.result("after")["verdict"])

    def test_what_a_step_says_about_itself(self):
        for script, want, message in (
                ("""echo '{"verdict":"UNSURE","message":"no baseline"}' >"$PIPE_REPORT"; exit 1""", 2, "no baseline"),
                ("""echo '{"verdict":"INFRA","message":"no network"}' >"$PIPE_REPORT"; exit 1""", 3, "no network"),
                ("""echo '{"verdict":"PASS"}' >"$PIPE_REPORT"; exit 1""", 1, "exit 1"),
                ("""echo '{"verdict":"FAIL","message":"wrong"}' >"$PIPE_REPORT" """, 1, "wrong"),
                ("""echo '{"verdct":"PASS"}' >"$PIPE_REPORT" """, 4, "unknown fields: verdct"),
                ("""echo '{"verdict":' >"$PIPE_REPORT"; exit 1""", 4, "is not JSON"),
                ("""echo '{"tests":{"run":0,"skipped":7,"why":{"no exe":7}}}' >"$PIPE_REPORT" """, 2, "ran no test (7 skipped: 7 no exe), so it proves nothing"),
                ("""echo '{"verdict":"PASS","message":"no exe here","tests":{"run":0,"skipped":1}}' >"$PIPE_REPORT" """, 0, "\nran no test: x (no exe here)\n"),
                ("""echo '{"tests":{"run":"3"}}' >"$PIPE_REPORT" """, 4, "tests must be"),
                ("""bash -c 'kill -SEGV $$'; exit $?""", 1, "a program in it ended by signal 11"),
                ("""ln -s /etc/hostname "$PIPE_OUT/b.log"; echo x >"$PIPE_OUT/c.x" """, 4, "is a link that leads out of its outputs"),
                ("""echo x >"$PIPE_OUT/a.txt" """, 4, "an output that its out does not name: a.txt"),
                ("""echo x >"$PIPE_OUT/b.log" """, 4, "made no file for its out 'c.*'")):
            with self.subTest(script):
                self.one(script, 'out = ["b.log", "c.*"]' if "b.log" in script else "")
                res, out = self.run_one(want)
                self.assertIn(message, out)
        self.one("""echo '{"tests":{"run":3,"skipped":1,"why":{"no exe":1}},"findings":[{"test":"A.b","file":"a.cs","line":8,"message":"not equal"}]}' """
                 '>"$PIPE_REPORT"; exit 1')
        res, out = self.run_one(1)
        self.assertEqual(3, res["tests"]["run"])
        self.assertRegex(out, r"1 FAIL  x  (exit 1|A\.b  a\.cs:8  not equal)")

    def test_a_step_that_writes_into_its_inputs(self):
        self.one('chmod u+w src/value.txt; echo 43 >src/value.txt', 'src = ["src/value.txt"]')
        res, out = self.run_one(4)
        self.assertIn("wrote into an input (view/src/src/value.txt)", out)
        with open(f"{self.repo}/src/value.txt", encoding="ascii") as f:
            self.assertEqual("42\n", f.read())

    def test_an_input_that_only_may_be_written_to(self):
        """What `chmod -R u+w` does when a machine clears away the folder of a run that was ended: its files are links to the store's, which
        a step of another run is reading. Nothing was written."""
        self.one('[ ! -w src/value.txt ] && chmod u+w src/value.txt && [ -w src/value.txt ]', 'src = ["src/value.txt"]')
        self.run_one(0)

    def test_a_step_that_starts_after_an_input_was_written_to(self):
        at = f"{self.home}/spoiled"
        # spoil goes on until copy runs, however long the engine needs to write down that wait has ended: a second was too short on a busy disk
        self.write("run/spoil.sh", f"#!/bin/bash\nchmod u+w src/value.txt; echo 43 >src/value.txt; touch {at}; until [ -e {at}.copied ]; do sleep 0.02; done\n")
        self.write("run/wait.sh", f"#!/bin/bash\nwhile [ ! -e {at} ]; do sleep 0.02; done\n")
        self.write("run/copy.sh", f'#!/bin/bash\ncp src/value.txt "$PIPE_OUT/v"; touch {at}.copied\n')
        self.steps("".join(f'[step.{n}]\nrun = "run/{n}.sh"\nwhy = "{n}"\nkind = "{kind}"\n{more}\n' for n, kind, more in (
            ("spoil", "check", 'src = ["src/value.txt"]'), ("wait", "check", ""), ("copy", "build", 'src = ["src/value.txt"]\ndeps = ["wait"]\nout = ["v"]'))) +
            '[target.t]\nwhy = "t"\nsteps = ["spoil", "copy"]\n')
        self.pipe("run", "t", "--cores", "4", want=4)
        self.assertEqual(("BROKEN", "BROKEN"), (self.result("copy")["verdict"], self.result("spoil")["verdict"]))

    def test_an_input_folder_is_out_of_reach(self):
        rel = f"{self.home}/my rel"
        os.makedirs(f"{rel}/sub")
        for n in ("sub/f", "run.sh"):
            with open(f"{rel}/{n}", "w", encoding="ascii") as f:
                f.write("#!/bin/sh\necho one\n")
        os.chmod(f"{rel}/run.sh", 0o755)
        os.symlink("sub/f", f"{rel}/link")
        before = {n: os.lstat(f"{rel}/{n}") for n in ("sub/f", "run.sh", "link")}

        def step(script):
            self.one(script, 'src = ["rel:**"]', more='[input.rel]\nwhy = "a folder"\n')
        step('cd "$PIPE_IN/rel"; stat -c "%a %h" sub/f run.sh; ./run.sh; readlink link')
        res, _ = self.run_one(0, "--input", f"rel={rel}")
        self.assertEqual("444 2\n555 2\none\nsub/f", self.pipe("log", "x", want=0).stdout.strip(), "a copy of its own, and one link to it")
        self.assertIn(f"--input 'rel={rel}'", res["again"])
        step('cd "$PIPE_IN/rel"; chmod u+w sub/f; echo two >sub/f')
        _, out = self.run_one(4, "--input", f"rel={rel}")
        self.assertIn("wrote into an input (view/in/rel/sub/f)", out)
        for n, was in before.items():
            now = os.lstat(f"{rel}/{n}")
            self.assertEqual((was.st_ino, was.st_mode, was.st_mtime_ns, was.st_size, 1), (now.st_ino, now.st_mode, now.st_mtime_ns, now.st_size, now.st_nlink), n)

    def test_red_then_a_new_run_that_is_green(self):
        self.one(f'n=$(cat {self.home}/n 2>/dev/null || echo 0); echo $((n + 1)) >{self.home}/n; [ "$n" -ge 2 ]', "")
        self.run_one(1)
        res, out = self.run_one(0)
        self.assertRegex(res["findings"][0]["message"], "^red before with the same inputs: FAIL, ")
        self.assertIn("green now, but red before with the same inputs: x (FAIL, ", out)

    def test_red_and_then_no_answer_is_red(self):
        for says in ("UNSURE", "INFRA"):
            with self.subTest(says):
                shutil.rmtree(f"{self.home}/seen", ignore_errors=True)
                self.one(f"""mkdir {self.home}/seen 2>/dev/null && {{ echo wrong; exit 1; }}; echo '{{"verdict":"{says}","message":"none"}}' >"$PIPE_REPORT"; exit 1""")
                res, out = self.run_one(1)
                self.assertIn("(its second try gave no answer: none)", out)
                self.assertEqual((1, says), (res["exit"], res["tries"][0]["verdict"]))

    def test_a_red_gate_stops_the_run(self):
        self.write("run/slow.sh", "#!/bin/sh\nsleep 200\n")
        self.write("run/no.sh", "#!/bin/sh\nexit 1\n")
        self.steps('[step.gate-a]\nrun = "run/no.sh"\nwhy = "a"\nkind = "check"\n[step.slow]\nrun = "run/slow.sh"\nwhy = "slow"\nkind = "build"\n'
                   '[target.t]\nwhy = "t"\nsteps = ["slow", "gate-a"]\n')
        began = time.monotonic()
        r = self.pipe("run", "t", "--cores", "2", want=1)   # with one core the slow step has it, and the gate waits
        self.assertLess(time.monotonic() - began, 100, "it waited for the slow step")   # a machine that is full takes 50 for all of it
        self.assertIn("the gate gate-a is FAIL", r.stdout)
        self.assertRegex(r.stdout, r"not run: slow \(because of the gate gate-a is FAIL")
        self.write("run/slow.sh", "#!/bin/sh\nsleep 0.2\n")
        self.assertIn("(1 passed, 1 red)", self.pipe("run", "t", "--keep-going", want=1).stdout)


    def test_a_step_can_be_interrupted(self):
        self.one("grep SigIgn /proc/self/status")
        self.run_one(0)
        ignored = int(self.pipe("log", "x", want=0).stdout.split()[-1], 16)
        self.assertEqual(0, ignored & (1 << signal.SIGINT - 1 | 1 << signal.SIGHUP - 1 | 1 << signal.SIGTERM - 1))


class NothingStaysBehind(SmallBuild):
    """118 compilers once outlived the job that started them. Each way to get away from a parent, with and without systemd."""
    AWAY = '''
        cd "$PIPE_OUT"
        setsid sleep 301 >/dev/null 2>&1 & echo $! >1
        timeout 300 sleep 302 & echo $! >2
        (setsid sh -c 'echo $$ >3; exec sleep 303' &)
        env -i setsid sh -c 'echo $$ >4; exec /bin/sleep 304' </dev/null >/dev/null 2>&1 &
        nohup sh -c 'trap "" TERM HUP INT; echo $$ >5; while :; do sleep 0.1; done' >/dev/null 2>&1 &
        while [ ! -s 3 ] || [ ! -s 4 ] || [ ! -s 5 ]; do sleep 0.02; done
        '''

    def pids(self, folder):
        out = []
        for n in "12345":
            with open(f"{folder}/{n}", encoding="ascii") as f:
                out.append(int(f.read()))
        return out

    def ended_as_a_whole(self, scopes):
        kept = f"{self.home}/pids"
        os.makedirs(kept)
        self.one(self.AWAY + f'cp ? {kept}/; rm ?', "")
        self.pipe("run", "x", want=0, PIPE_SCOPES=scopes)
        self.assertEqual([], [p for p in self.pids(kept) if alive(p)])
        self.assertRegex(self.pipe("log", "x", want=0).stdout, r"pipe: \d+ processes were still there when the step had ended")

    def engine_killed(self, scopes):
        kept = f"{self.home}/pids"
        os.makedirs(kept)
        self.one(self.AWAY + f'cp ? {kept}/; touch {kept}/ready; sleep 300', "")
        p = subprocess.Popen([sys.executable, f"{PIPE}/pipe", "run", "x"], cwd=self.repo, env=self.env(PIPE_SCOPES=scopes),
                             stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        try:
            until = time.monotonic() + 100
            while not os.path.exists(f"{kept}/ready"):
                self.assertLess(time.monotonic(), until, "the step never came up")
                time.sleep(0.02)
            pids = self.pids(kept)
            self.assertEqual(5, sum(map(alive, pids)))
        finally:
            p.kill()
            p.wait()
        until = time.monotonic() + 10
        while any(map(alive, pids)) and time.monotonic() < until:
            time.sleep(0.02)
        self.assertEqual([], [x for x in pids if alive(x)])

    def test_the_step_ended_without_systemd(self):
        self.ended_as_a_whole("none")

    def test_the_engine_was_killed_without_systemd(self):
        self.engine_killed("none")

    def scopes(self):
        import execute
        kind = execute.scope_kind()
        if not kind:
            self.skipTest("no systemd that gives scopes on this machine")
        return kind

    def test_the_step_ended_in_a_scope(self):
        self.ended_as_a_whole(self.scopes())

    def test_the_engine_was_killed_with_a_scope(self):
        self.engine_killed(self.scopes())

    def test_memory_without_systemd(self):
        self.one(Faults.EAT % 40, "ram_gb = 0.1")
        self.pipe("run", "x", want=3, PIPE_SCOPES="none")
        self.assertIn("used more than its ram_gb", self.result("x")["findings"][0]["message"])

    def kinds(self):
        import execute
        return dict.fromkeys(("none", execute.scope_kind() or "none"))

    # the step's watcher, the keeper above it, and the engine
    ABOVE = "w=$PPID; k=$(awk '{print $4}' /proc/$w/stat); e=$(awk '{print $4}' /proc/$k/stat)\n"

    def test_the_watcher_was_killed(self):
        kept = f"{self.home}/pids"
        os.makedirs(kept)
        for scopes in self.kinds():
            # without the keeper the watcher still sees the step to its end; without the watcher there is no answer
            for who, away, nap, want in (("$k", "env -i setsid /bin/sleep 305", 0.2, 0), ("$w", "env -i setsid /bin/sleep 305", 300, 3), ("$k $w", "setsid sleep 305", 300, 3)):
                with self.subTest(scopes=scopes, who=who):
                    self.one(self.ABOVE + f"{away} & echo $! >{kept}/1; kill -9 {who}; sleep {nap}", "")
                    self.pipe("run", "x", want=want, PIPE_SCOPES=scopes)
                    if want:
                        self.assertIn("the step's watcher ended without an answer", self.result("x")["findings"][0]["message"])
                    with open(f"{kept}/1", encoding="ascii") as f:
                        self.assertFalse(alive(int(f.read())))

    def test_the_engine_and_both_watchers_were_killed(self):
        for scopes in self.kinds():
            with self.subTest(scopes):
                pid = f"{self.home}/pid-{scopes}"
                self.one(f"if [ -e {pid} ]; then ! grep '^State:.[^Z]' /proc/$(cat {pid})/status 2>/dev/null; exit; fi\n" + self.ABOVE +
                         f"setsid sleep 305 & echo $! >{pid}; kill -9 $e $k $w; sleep 300", "")
                self.pipe("run", "x", want=-9, PIPE_SCOPES=scopes)
                self.pipe("run", "x", want=0, PIPE_SCOPES=scopes)
                with open(pid, encoding="ascii") as f:
                    self.assertFalse(alive(int(f.read())), "the next engine ends what is left before it starts a step")

    def test_every_step_has_a_scope(self):
        kind = self.scopes()
        self.write("run/where.sh", "#!/bin/sh\ncat /proc/self/cgroup\n")
        self.steps("".join(f'[step.n{i}]\nrun = "run/where.sh"\nwhy = "{i}"\nkind = "check"\n' for i in range(6)) +
                   '[target.t]\nwhy = "t"\nsteps = ["n0", "n1", "n2", "n3", "n4", "n5"]\n')
        self.pipe("run", "t", "--cores", "6", "--ram-gb", "12", want=0, PIPE_SCOPES="auto")  # auto: all six ask at once whether there are scopes
        for i in range(6):
            self.assertRegex(self.pipe("log", f"n{i}", want=0).stdout, r"/pipe-step-[0-9a-f-]+\.scope", kind)

    def test_steps_that_go_before_the_rest_of_the_machine(self):
        """A group has no cpu.weight while nothing beside it has one either: then it counts as 100."""
        self.scopes()
        self.write("run/weight.sh", """#!/bin/sh\necho "weight $(cat "/sys/fs/cgroup$(sed -n 's/^0:://p' /proc/self/cgroup)/cpu.weight" 2>/dev/null || echo 100)"\n""")
        self.steps("".join(f'[step.{n}]\nrun = "run/weight.sh"\nwhy = "{n}"\nkind = "check"\n' for n in ("a", "ab")) +
                   '[target.t]\nwhy = "t"\nsteps = ["a", "ab"]\n')
        self.pipe("run", "t", want=0, PIPE_SCOPES="auto", PIPE_FIRST="x a")
        self.assertIn("weight 1000\n", self.pipe("log", "a", want=0).stdout)
        self.assertRegex(self.pipe("log", "ab", want=0).stdout, r"weight (?!1000\n)\d+\n")


if __name__ == "__main__":
    unittest.main()
