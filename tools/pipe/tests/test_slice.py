# SPDX-License-Identifier: MIT
"""A run on a machine whose jobs have a memory limit together: everything of it lies in one slice, and nothing of it stays."""
import collections
import json
import os
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import types
import unittest
from unittest import mock

from tests.made_up import alive
from tests.made_up_door import SLOW, Several

import execute
import hold
import runs
import seal as seals
import slices
from formats import PipeError

GB = 1 << 30


class Names(unittest.TestCase):
    def test_the_slice_of_a_run(self):
        with mock.patch.dict(os.environ):
            os.environ.pop("PIPE_SLICE", None)
            self.assertEqual("kiln-jobs-pipe_1225_all_x_g1.slice", slices.name_of("kiln-pipe-1225-all-x.g1"))
            self.assertEqual(2, slices.name_of("a-b--c").count("-"), "a dash more would put it into another slice")

    def test_where_pipe_is(self):
        run = "/kiln.slice/kiln-jobs.slice/kiln-jobs-pipe_x.slice"
        for path, want in ((f"{run}/kiln-pipe-x.service", "kiln-jobs-pipe_x.slice"), ("/kiln.slice/kiln-jobs.slice/kiln-jobs-job_s1_x.slice/kiln-job-s1.scope", "kiln-jobs-job_s1_x.slice"),
                           ("/kiln.slice/kiln-jobs.slice/kiln-x.service", ""), ("/user.slice/user-1000.slice/session-1.scope", ""), ("/", ""), ("", "")):
            with self.subTest(path), mock.patch.object(slices, "group", return_value=path), mock.patch.dict(os.environ):
                os.environ.pop("PIPE_SLICE", None)
                self.assertEqual(want, slices.inside())
                os.environ["PIPE_SLICE"] = ""
                self.assertEqual("", slices.inside(), "switched off")

    def limited(self, most="123", sudo=0):
        said = {"systemctl": (0, most + "\n", ""), "sudo": (sudo, "", "")}
        slices.sudo.cache_clear()
        self.addCleanup(slices.sudo.cache_clear)
        with mock.patch.object(slices, "_run", lambda *w, **_: said[w[0]]), mock.patch.object(slices.os.path, "exists", return_value=True):
            return slices.limited()

    def test_only_where_there_is_a_limit_and_sudo(self):
        self.assertTrue(self.limited())
        self.assertFalse(self.limited("infinity"))
        self.assertFalse(self.limited(""), "no systemd")
        self.assertFalse(self.limited(sudo=1))
        with mock.patch.dict(os.environ, PIPE_SLICE=""):
            self.assertFalse(self.limited())

    def test_a_step_that_goes_first_says_so_to_systemd(self):
        asked = []
        for weight, want in ((0, []), (1000, ["CPUWeight", "t", "1000"])):
            with mock.patch.object(slices, "_run", side_effect=lambda *w, **_: asked.append(w) or (0, "", "")), \
                    mock.patch.object(slices, "group", return_value="/a/x.scope"), mock.patch.object(slices, "inside", return_value="a"):
                self.assertEqual("", slices.take(1, "x.scope", 100, weight))
            words = list(asked[-1])
            at = words.index("CPUWeight") if "CPUWeight" in words else len(words)
            self.assertEqual(want, words[at:at + 3])
            self.assertEqual(str((len(words) - words.index("fail") - 4) // 3), words[words.index("fail") + 1], "busctl wants the number of properties")

    def test_no_more_memory_than_the_slice_allows(self):
        with mock.patch.object(runs, "_group_text", lambda g, name: str(28 * GB) if (g, name) == ("/sys/fs/cgroup/a.slice", "memory.max") else "max"), \
                mock.patch.object(runs, "_groups", return_value=["/sys/fs/cgroup/a.slice/b", "/sys/fs/cgroup/a.slice", "/sys/fs/cgroup"]):
            for inside, given, want in (("b", 32, 28), ("b", 4, 4), ("", 32, 32)):
                with self.subTest(inside=inside, given=given), mock.patch.object(slices, "inside", return_value=inside):
                    self.assertEqual(want, runs.Machine(1, given).ram_gb)
                    with mock.patch.dict(os.environ, PIPE_RAM_GB=str(given)):
                        self.assertEqual(want, runs.Machine(1).ram_gb)
        with mock.patch.object(runs, "_groups", return_value=[]), mock.patch.object(slices, "inside", return_value="b"):
            self.assertEqual(32, runs.Machine(1, 32).ram_gb, "a slice without a limit")


class Sealed(unittest.TestCase):
    """What a container says about its memory, and whose limit it was."""

    def ended(self, reached, parent=("--cgroup-parent", "x.slice"), why="memory"):
        seal = seals.Seal.__new__(seals.Seal)
        seal.files, seal.parent = frozenset(), list(parent)
        with tempfile.TemporaryDirectory() as tmp, mock.patch.multiple(
                seal, create=True, _command=mock.DEFAULT, _watch=mock.DEFAULT, _facts=mock.DEFAULT, _read=lambda *_: execute.Ended(why, None, note="x")), \
                mock.patch.object(runs, "limits_reached", side_effect=reached):
            step = collections.namedtuple("Step", "name src")("s", ())
            limits = execute.Limits(cores=1, ram_gb=1, limit_s=1, env={}, caches={}, log=f"{tmp}/log", tmp=f"{tmp}/t", home=tmp, report=f"{tmp}/r", stop=threading.Event())
            return seal.run_step(step, execute.View(tmp, tmp, tmp), tmp, limits)

    def test_whose_limit_it_was(self):
        self.assertEqual("memory", self.ended([3, 3]).why, "the step's own")
        r = self.ended([3, 4])
        self.assertEqual("machinery", r.why, "that of all jobs together")
        self.assertIn("had no memory left", r.note)
        self.assertEqual("memory", self.ended([3, 4], parent=()).why, "the container is not below the limits that pipe is below")
        self.assertEqual("exit", self.ended([3, 4], why="exit").why)


class Told(Several):
    """systemd ends a scope with SIGTERM when the kernel has ended a process in it, and that looks like a person who ends the step."""

    def verdict(self, kernel):
        path = f"{self.repo}/tools/pipe/supervise.py"
        with open(path, encoding="utf-8") as f:
            text = f.read()
        with open(path, "w", encoding="utf-8") as f:
            f.write(text.replace("    by_kernel = group.killed_for_memory()\n", f"    by_kernel = {kernel!r} if ended else ''\n"))
        self.slow(0)
        self.write("run/slow.sh", "#!/bin/sh\nkill -TERM $PPID\nsleep 20\n")
        self.commit()
        self.home_run("slow1", want=None)
        return self.made()["slow1"]["verdict"]

    def test_the_kernel_ended_a_process_of_it(self):
        self.assertEqual("INFRA", self.verdict("machine"))

    def test_somebody_ended_it(self):
        self.assertEqual("STOPPED", self.verdict(""))


class OwnContainers(unittest.TestCase):
    """Those that a step starts itself, with `docker` from its PATH."""
    SLICE = "/kiln.slice/kiln-jobs.slice/kiln-jobs-pipe_x.slice"

    def test_the_docker_in_front_of_path(self):
        name, path = self.SLICE.rpartition("/")[2], self.SLICE
        with tempfile.TemporaryDirectory(prefix="pipe-test-") as d:
            with open(f"{d}/docker", "w", encoding="ascii") as f:
                f.write('#!/bin/sh\nprintf "%s|" "$@"\n')
            os.chmod(f"{d}/docker", 0o755)
            env = {"PATH": f"/nowhere:{execute.HERE}/shims:{d}:/usr/bin:/bin", "PIPE_DOCKER_SLICE": path}
            for words, want, more in (("docker run --rm 'a b' c", f"run|--cgroup-parent|{name}|--rm|a b|c|", {}), ("docker create x", f"create|--cgroup-parent|{name}|x|", {}),
                                      ("docker container run x", f"container|run|--cgroup-parent|{name}|x|", {}), ("docker build -t x .", f"build|--cgroup-parent|{path}|-t|x|.|", {}),
                                      ("docker build -t x .", f"build|--cgroup-parent|{name}|-t|x|.|", {"DOCKER_BUILDKIT": "0"}),
                                      ("docker buildx build .", f"buildx|build|--cgroup-parent|{path}|.|", {"DOCKER_BUILDKIT": "0"}),
                                      ("docker buildx build --builder b .", "buildx|build|--builder|b|.|", {}), ("docker buildx build --builder=b .", "buildx|build|--builder=b|.|", {}),
                                      ("docker image rm run", "image|rm|run|", {}), ("docker exec x run y", "exec|x|run|y|", {}), ("docker ps", "ps|", {}), ("docker", "|", {}),
                                      ("docker run x", "run|x|", {"PIPE_DOCKER_SLICE": ""}), ("bash -c 'docker run x'", f"run|--cgroup-parent|{name}|x|", {})):
                with self.subTest(words, **more):
                    r = subprocess.run(["bash", "-c", words], env={**env, **more}, capture_output=True, text=True, timeout=20)
                    self.assertEqual((0, want), (r.returncode, r.stdout), r.stderr)
            os.unlink(f"{d}/docker")
            r = subprocess.run(["/bin/bash", f"{execute.HERE}/shims/docker", "ps"], env={"PATH": f"{execute.HERE}/shims:{d}"}, capture_output=True, text=True, timeout=20)
            self.assertEqual((127, "docker: not found on PATH\n"), (r.returncode, r.stderr))

    def test_which_steps_get_it(self):
        engine = types.SimpleNamespace(all_cores=8, sealing=threading.Lock(), _slice=None, lists={}, run=types.SimpleNamespace(mark="m"), tree=types.SimpleNamespace(submodules=lambda _: {}))
        engine._docker_slice = lambda: execute.Engine._docker_slice(engine)
        for there, needs, want in ((["--cgroup-parent", self.SLICE], ("docker",), self.SLICE), ([], ("docker",), None), (["--cgroup-parent", self.SLICE], ("g++",), None)):
            engine._slice = None
            step = types.SimpleNamespace(name="s", kind="check", env=(), private=(), out=(), stamp=False, src=(), needs=needs)
            with self.subTest(there=there, needs=needs), mock.patch.object(seals.images(), "cgroup_parent", return_value=there) as asked:
                env = [execute.Engine._env(engine, step, 1, 1) for _ in range(2)][-1]
                self.assertEqual((want, want is not None, int("docker" in needs)), (env.get("PIPE_DOCKER_SLICE"), env["PATH"].startswith(f"{execute.HERE}/shims:"), asked.call_count))
        engine._slice = None
        with mock.patch.object(seals.images(), "cgroup_parent", side_effect=seals.images().ImageError("docker does not answer")), self.assertRaisesRegex(PipeError, "does not answer") as e:
            execute.Engine._docker_slice(engine)
        self.assertEqual("INFRA", e.exception.verdict)


def _can():
    return slices.sudo() and os.path.exists("/sys/fs/cgroup/cgroup.controllers") and os.path.exists("/run/systemd/system")


@unittest.skipUnless(_can(), "no systemd here, or sudo asks for a password")
class InSlice(Several):
    """With a slice of the test's own in the place of kiln-jobs.slice."""
    MOST = 4 * GB

    def setUp(self):
        super().setUp()
        self.base = f"pipetest{os.urandom(4).hex()}"
        self.unit = f"kiln-pipe-{self.base}.g1"
        self.of = f"{self.base}-pipe_{self.base}_g1.slice"
        self.root("systemctl", "set-property", "--runtime", f"{self.base}.slice", f"MemoryMax={self.MOST}", "MemorySwapMax=0")
        self.addCleanup(self.root, "systemctl", "revert", f"{self.base}.slice", check=False)
        self.root("systemctl", "start", f"{self.base}.slice")   # a slice that never ran keeps its empty group when it is stopped
        self.addCleanup(self.root, "systemctl", "stop", f"{self.base}.slice", check=False)
        self.addCleanup(self.root, "systemctl", "stop", f"{self.unit}.service", check=False)
        patch = mock.patch.dict(os.environ, PIPE_SLICE=f"{self.base}.slice")
        patch.start()
        self.addCleanup(patch.stop)

    @staticmethod
    def root(*words, check=True):
        return subprocess.run(["sudo", "-n", *words], check=check, stdin=subprocess.DEVNULL, capture_output=True, text=True).stdout

    def hold(self, **more):
        return self.start("one", "hold", "--post", self.box("one"), "--unit", self.unit, "--", "run", "all", "--cores", "2", "--ram-gb", "64",
                          PIPE_SLICE=f"{self.base}.slice", PIPE_SCOPES="auto", PIPE_DOOR_FIRST_S="0", **more)

    def steps_that_look(self, then, more=""):
        """slow1 and slow2 write down where and as whom they run, start something that gets away from its parent, and go on as `then` says."""
        self.slow(0, SLOW.replace("cores = 2", f"cores = 2\nram_gb = 0.25\n{more}"))
        self.write("run/slow.sh", f'''
            #!/bin/bash
            env -i setsid sh -c 'echo $$ >>{self.home}/pids; exec sleep 300' </dev/null >/dev/null 2>&1 &
            while [ ! -s {self.home}/pids ]; do sleep 0.02; done
            {{ cat /proc/self/cgroup; id -u; cat /proc/self/oom_score_adj; }} >"{self.home}/look-$1"
            echo $$ >>"{self.home}/ran-$1"
            {then}
            ''')
        self.commit()

    def looked(self, n=1):
        with open(f"{self.home}/look-{n}", encoding="ascii") as f:
            return f.read().split()

    def main_pid(self):
        return int(slices.show(f"{self.unit}.service", "MainPID") or 0)

    def nothing_left(self):
        self.until(lambda: slices.show(self.of, "ActiveState") == "inactive" and slices.show(f"{self.unit}.service", "ActiveState") == "inactive", "the end of the slice")
        self.assertFalse(os.path.exists(f"/sys/fs/cgroup/{self.base}.slice/{self.of}"))
        marks = [runs.Run(f"{self.home}/one/runs/{n}").mark for n in os.listdir(f"{self.home}/one/runs") if not n.startswith(".")]
        units = subprocess.run(["systemctl", "list-units", "--all", "--plain", "--no-legend"], capture_output=True, text=True).stdout.splitlines()
        self.assertEqual([], [u.split()[0] for u in units if any(x in u for x in (f"{self.base}-pipe_", self.unit, *marks))])
        with open(f"{self.home}/pids", encoding="ascii") as f:
            self.assertEqual([], [p for p in map(int, f.read().split()) if alive(p)])
        self.assertEqual([], [f"{b}/{n}" for b, dirs, files in os.walk(self.home) for n in dirs + files if os.lstat(f"{b}/{n}").st_uid != os.getuid()], "made by somebody else")


class Below(InSlice):
    def test_who_started_it_is_killed_and_the_run_goes_on(self):
        self.steps_that_look(f'while [ ! -e "{self.home}/go" ]; do sleep 0.05; done')
        p = self.hold()
        self.until(lambda: self.ran(1) + self.ran(2) >= 1, "a slow step")
        self.kill(p)
        engine = self.main_pid()
        self.assertEqual(f"/{self.base}.slice/{self.of}/{self.unit}.service", slices.group(engine))
        self.assertEqual(os.getuid(), os.stat(f"/proc/{engine}").st_uid)
        with open(f"/proc/{engine}/oom_score_adj", encoding="ascii") as f:
            rather = int(f.read())
        asked = subprocess.run(["sudo", "-n", "systemctl", "restart", f"{self.unit}.service"], stdin=subprocess.DEVNULL, capture_output=True, text=True)
        self.assertIn("refuse", asked.stderr, "as needrestart does after the machine's daily update")
        time.sleep(1)
        self.assertEqual(engine, self.main_pid())
        with open(f"{self.home}/go", "w", encoding="ascii"):
            pass
        self.until(lambda: self.lines() and self.lines()[-1]["ev"] == "done", "the end of the run")
        self.assertEqual("PASS", self.lines()[-1]["verdict"])
        self.assertEqual((1, 1), (self.ran(1), self.ran(2)))
        self.assertEqual(4, next(e["ram_gb"] for e in self.lines() if e["ev"] == "begin"), "--ram-gb 64, and the slice allows 4")
        for n in (1, 2):
            where, uid, score = self.looked(n)
            self.assertRegex(where, rf"^0::/{self.base}\.slice/{self.of}/pipe-step-[0-9a-f-]+\.scope$")
            self.assertEqual(os.getuid(), int(uid))
            self.assertGreaterEqual(int(score), rather + 100, "without memory the kernel takes a step before the engine")
        self.nothing_left()

    def test_the_engine_is_killed(self):
        """With its steps' watchers, so that nothing but systemd is there to end what they had started."""
        self.steps_that_look("sleep 300")
        p = self.hold()
        self.until(lambda: self.ran(1) + self.ran(2) >= 1, "a slow step")
        self.kill(p)
        pids = [self.main_pid()]
        for folder in os.listdir(f"/sys/fs/cgroup/{self.base}.slice/{self.of}"):
            if folder.endswith(".scope"):
                with open(f"/sys/fs/cgroup/{self.base}.slice/{self.of}/{folder}/cgroup.procs", encoding="ascii") as f:
                    pids += [int(x) for x in f.read().split() if b"supervise.py" in open(f"/proc/{int(x)}/cmdline", "rb").read()]
        self.assertGreaterEqual(len(pids), 3, "the engine, a watcher and its keeper")
        subprocess.run(["kill", "-9", *map(str, pids)], check=True)
        self.nothing_left()
        with open(f"{self.box('one')}/engine.log", encoding="utf-8") as f:
            self.assertIn("pipe: ended what the engine had left: pipe-step-", f.read())

    def test_the_engine_is_started_again(self):
        """While systemd is still ending the slice of the one before."""
        self.steps_that_look(f'[ -e "{self.home}/go" ] || sleep 300')
        p = self.hold()
        self.until(lambda: self.ran(1) + self.ran(2) >= 1, "a slow step")
        with open(f"{self.home}/go", "w", encoding="ascii"):
            pass
        os.kill(self.main_pid(), 9)
        self.ended(p, "one")
        self.assertEqual(("PASS", 2), (self.lines()[-1]["verdict"], [e["ev"] for e in self.lines()].count("begin")))
        self.nothing_left()

    def test_an_engine_that_is_just_coming_is_left_alone(self):
        """Its connection was cut at once, and the next `pipe hold` is there before the engine holds its post box."""
        self.steps_that_look("true")
        path = f"{self.repo}/tools/pipe/pipe"
        with open(path, encoding="utf-8") as f:
            text = f.read()
        with open(path, "w", encoding="utf-8") as f:
            f.write(text.replace("import argparse\n", "import argparse, sys, time\nsys.argv[1] == 'run' and time.sleep(4)\n", 1))
        self.commit()
        p = self.hold()
        self.until(self.main_pid, "the unit")
        engine = self.main_pid()
        self.kill(p)
        self.assertEqual([], self.lines(), "too late for this test")
        self.ended(self.hold(), "one")
        self.assertEqual([engine], [e["pid"] for e in self.lines() if e["ev"] == "begin"])
        self.nothing_left()

    def test_its_time_is_up(self):
        self.steps_that_look("sleep 300")
        p = self.hold(PIPE_UNIT_MAX_S="6")
        self.ended(p, "one")
        self.assertEqual(("done", "STOPPED"), (self.lines()[-1]["ev"], self.lines()[-1]["verdict"]))
        self.assertGreaterEqual(self.ran(1) + self.ran(2), 1)
        self.nothing_left()

    def test_what_nobody_ended_is_swept(self):
        """Its unit is gone, and what should have ended the slice was killed too. A run that works stays."""
        kept = f"{self.base}-pipe_works.slice"
        for unit, of in ((f"{self.base}a.scope", self.of), (f"{self.base}b.service", kept)):
            how = ["--scope"] if unit.endswith("scope") else []
            subprocess.Popen(["sudo", "-n", "systemd-run", "--quiet", "--collect", f"--uid={os.getuid()}", *how, f"--unit={unit}", f"--slice={of}", "sleep", "300"],
                             stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            self.addCleanup(self.root, "systemctl", "stop", unit, check=False)
        state = lambda: [slices.show(of, "ActiveState") for of in (self.of, kept)]
        self.until(lambda: state() == ["active", "active"] and slices.show(f"{self.base}b.service", "ActiveState") == "active", "both slices")
        slices.sweep()
        self.assertEqual(["active", "active"], state(), "they are too young")
        with mock.patch.object(slices, "YOUNG_S", 0):
            slices.sweep()
        self.assertEqual(["inactive", "active"], state())

    def test_containers_go_too(self):
        """Also one that was made and never started, and one that a step started itself without a word about its slice."""
        if not shutil.which("docker") or subprocess.run(["docker", "info", "--format", "{{.CgroupDriver}}"], capture_output=True, text=True).stdout.strip() != "systemd":
            self.skipTest("no Docker here that systemd counts")
        image = f"{self.base}:t"
        tar = subprocess.run(["tar", "-c", "--files-from", "/dev/null"], check=True, capture_output=True).stdout
        subprocess.run(["docker", "import", "-", image], input=tar, check=True, capture_output=True)
        self.addCleanup(subprocess.run, ["docker", "rmi", "--force", image], capture_output=True)
        mounts = [x for d in ("/usr", "/bin", "/lib", "/lib64") if os.path.exists(d) for x in ("--volume", f"{d}:{d}:ro")]
        own = f"{self.base}-own"
        with open(f"{execute.HERE}/../../pipeline/image/image.py", encoding="utf-8") as f:
            self.write("pipeline/image/image.py", f.read())
        self.steps_that_look(f"docker run --detach --name {own} --network none {' '.join(mounts)} {image} /bin/sleep 300 && touch {self.home}/started; sleep 300", 'needs = ["docker"]')
        self.addCleanup(subprocess.run, ["docker", "rm", "--force", own], capture_output=True)
        p = self.hold()
        self.until(lambda: os.path.exists(f"{self.home}/started"), "a container that a step starts")
        pid = subprocess.run(["docker", "inspect", "--format", "{{.State.Pid}}", own], check=True, capture_output=True, text=True).stdout.strip()
        self.assertIn(f"/{self.of}/", slices.group(pid))
        for name, verb, of in (("runs", ("run", "--detach"), self.of), ("made", ("create",), self.of), ("other", ("create",), f"{self.base}-pipe_other.slice")):
            subprocess.run(["docker", *verb, "--name", f"{self.base}-{name}", "--network", "none", "--cgroup-parent", of, *mounts, image, "/bin/sleep", "300"], check=True, capture_output=True)
            self.addCleanup(subprocess.run, ["docker", "rm", "--force", f"{self.base}-{name}"], capture_output=True)
        self.kill(p)
        os.kill(self.main_pid(), 9)
        self.nothing_left()
        there = subprocess.run(["docker", "ps", "--all", "--format", "{{.Names}}"], check=True, capture_output=True, text=True).stdout.split()
        self.assertEqual([f"{self.base}-other"], [n for n in there if n.startswith(self.base)])

    def test_a_step_without_a_scope_does_not_start(self):
        self.steps_that_look("true")
        with open(f"{self.repo}/tools/pipe/slices.py", "a", encoding="utf-8") as f:   # as if systemd refused
            f.write("\n\ntake = lambda *_: 'systemd said no'\n")
        self.commit()
        with open(f"{self.home}/pids", "w", encoding="ascii"):
            pass
        self.ended(self.hold(), "one")
        self.assertEqual((0, 0), (self.ran(1), self.ran(2)))
        with open(f"{self.box('one')}/end.json", encoding="utf-8") as f:
            self.assertEqual(3, json.load(f)["exit"])
        self.assertIn("gave the step no scope of its own in", json.dumps(self.lines()))
        self.nothing_left()


@unittest.skipUnless(os.environ.get("PIPE_TEST_KERNEL") == "1", "makes the kernel kill for memory; PIPE_TEST_KERNEL=1 on a machine of your own")
class NoMemoryLeft(InSlice):
    """All jobs together are at their limit, and the step itself is not."""
    MOST = GB // 2
    EATS = "import os, time; os.fork(); x = bytearray(150 << 20); time.sleep(300)"   # two, each smaller than the step: the kernel takes the biggest

    def test_it_is_no_red_step(self):
        self.steps_that_look("sleep 1; exec python3 -c 'x = bytearray(220 << 20); import time; time.sleep(1)'")
        other = subprocess.Popen(["sudo", "-n", "systemd-run", "--quiet", "--collect", "--scope", f"--slice={self.base}-other.slice", f"--uid={os.getuid()}", sys.executable, "-c",
                                  self.EATS], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        self.addCleanup(other.wait)
        self.addCleanup(self.root, "systemctl", "stop", f"{self.base}-other.slice", check=False)
        self.ended(self.hold(), "one")
        self.assertIsNone(other.poll(), "somebody else's job, which is smaller, is not what goes")
        r = self.made()["slow1"]
        self.assertEqual("INFRA", r["verdict"])
        self.assertIn("had no memory left", r["findings"][0]["message"])
        self.assertEqual([0.25] * 3, [e["ram_gb"] for e in self.lines() if e["ev"] == "start" and e["step"] == "slow1"], "more for the step would not help")
        self.assertEqual(1, [e["ev"] for e in self.lines()].count("begin"), "the engine lives")
        self.nothing_left()

    def test_nor_is_it_with_a_users_own_systemd(self):
        """Its default is to end the whole scope then, with SIGTERM. That is not somebody who stops the run."""
        env = {"XDG_RUNTIME_DIR": f"/run/user/{os.getuid()}", **os.environ}
        user = lambda *words: subprocess.run(["systemctl", "--user", *words], env=env, capture_output=True)
        if user("set-property", "--runtime", f"{self.base}.slice", f"MemoryMax={self.MOST}", "MemorySwapMax=0").returncode:
            self.skipTest("this user has no systemd here")
        self.addCleanup(user, "revert", f"{self.base}.slice")
        self.addCleanup(user, "stop", f"{self.base}.slice")
        self.slow(0, SLOW.replace("cores = 2", "cores = 2\nram_gb = 0.25"))
        below = ["systemd-run", "--user", "--quiet", "--collect", "--scope", f"--slice={self.base}.slice"]
        other = subprocess.Popen([*below, sys.executable, "-c", self.EATS], env=env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        self.addCleanup(other.wait)
        self.addCleanup(other.kill)
        self.write("run/slow.sh", "#!/bin/bash\necho 900 >/proc/self/oom_score_adj\nexec python3 -c 'x = bytearray(220 << 20); import time; time.sleep(1)'\n")
        self.commit()
        env = {**self.place("one", PIPE_SCOPES="user", PIPE_SLICE=""), "XDG_RUNTIME_DIR": env["XDG_RUNTIME_DIR"]}
        r = subprocess.run([*below, sys.executable, f"{self.repo}/tools/pipe/pipe", "run", "slow1", "--cores", "2", "--ram-gb", "1"], cwd=self.repo, env=env, capture_output=True, text=True)
        self.assertEqual("INFRA", self.made()["slow1"]["verdict"], (r.stdout, r.stderr))
        self.assertEqual(3, r.returncode)
        self.assertIn("had no memory left", self.made()["slow1"]["findings"][0]["message"])


if __name__ == "__main__":
    unittest.main()
