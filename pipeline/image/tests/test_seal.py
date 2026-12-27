# SPDX-License-Identifier: MIT
"""The seal, with real containers of the build image. Skipped, and says so, on a machine without the image."""
import collections
import concurrent.futures
import fcntl
import json
import os
import pathlib
import re
import signal
import subprocess
import sys
import tempfile
import textwrap
import threading
import time
import unittest
from unittest import mock

PIPE = os.path.join(os.path.dirname(os.path.abspath(__file__)), "../../../tools/pipe")
if PIPE not in sys.path:
    sys.path.insert(0, PIPE)
import execute  # noqa: E402
import seal as seals  # noqa: E402
from formats import PipeError  # noqa: E402

Step = collections.namedtuple("Step", "name run src kind inputs", defaults=((),))
REPOSITORY = {"run.sh", "a.txt", "docs/other.txt", "native/include/kiln/x.h", "sub/rust-toolchain.toml", "third/party"}  # the last: a submodule

try:
    SEAL, WHY = seals.Seal(REPOSITORY), ""
except PipeError as e:
    SEAL, WHY = None, str(e)


def processes(marker):
    """The processes of this machine, in containers too, whose command line holds the marker."""
    out = []
    for pid in filter(str.isdigit, os.listdir("/proc")):
        try:
            with open(f"/proc/{pid}/cmdline", "rb") as f:
                if marker.encode() in f.read() and int(pid) != os.getpid():
                    out.append(pid)
        except OSError:
            pass
    return out


def containers(step, label="kiln.step"):
    return subprocess.run(["docker", "ps", "-aq", "--filter", f"label={label}={step}"], check=True, capture_output=True, text=True).stdout.split()


def sweep(value, label="kiln.step"):
    """Ends what a red test left, without the code under test: the machine belongs to others too."""
    for box in containers(value, label):
        subprocess.run(["docker", "rm", "--force", box], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)


def stubborn(run, marker):
    """A container of this run that does not end when its engine does."""
    subprocess.run(["docker", "run", "--detach", "--interactive", "--rm", "--network", "none", "--label", f"kiln.run={run}", "--entrypoint", "sleep",
                    SEAL.image, marker], check=True, stdout=subprocess.DEVNULL)


def free(path):
    """Does nobody hold this file's lock?"""
    with open(path, "a", encoding="ascii") as f:
        try:
            fcntl.flock(f, fcntl.LOCK_EX | fcntl.LOCK_NB)
            return True
        except BlockingIOError:
            return False


def wait(what, seconds=15):
    until = time.monotonic() + seconds
    while not (got := what()) and time.monotonic() < until:
        time.sleep(0.05)
    return got


class Case:
    """One made-up step: its script, its files, what it may use."""

    def __init__(self, tmp, script, files=None, src=None, name=None, **limits):
        self.tmp, self.name = tmp, name or f"t{os.urandom(4).hex()}"
        files = {"run.sh": "#!/bin/bash\n" + textwrap.dedent(script), **(files or {})}
        for d in ("src", "dep", "in", "out", "tmp", "home"):
            os.makedirs(f"{tmp}/{d}")
        for path, text in files.items():
            os.makedirs(os.path.dirname(f"{tmp}/src/{path}"), exist_ok=True)
            with open(f"{tmp}/src/{path}", "w", encoding="utf-8") as f:
                f.write(text)
        os.chmod(f"{tmp}/src/run.sh", 0o755)
        self.step = Step(self.name, ("run.sh",), tuple(sorted(src if src is not None else files)), "build")
        self.view = execute.View(f"{tmp}/src", f"{tmp}/dep", f"{tmp}/in")
        self.out = f"{tmp}/out"
        self.limits = execute.Limits(**{**dict(cores=2, ram_gb=1, limit_s=60, env={"LANG": "C.UTF-8", "TZ": "UTC"}, caches={}, log=f"{tmp}/log.txt",
                                               tmp=f"{tmp}/tmp", home=f"{tmp}/home", report=f"{tmp}/report.json", stop=threading.Event()), **limits})

    def run(self, seal=None):
        return (seal or SEAL).run_step(self.step, self.view, self.out, self.limits)

    @property
    def log(self):
        with open(self.limits.log, encoding="utf-8") as f:
            return f.read()

    def read(self, name):
        with open(f"{self.tmp}/{name}", encoding="utf-8") as f:
            return f.read()


class Sealed(unittest.TestCase):
    def setUp(self):
        if WHY:
            self.skipTest(WHY)

    def case(self, script, *args, **kw):
        tmp = tempfile.TemporaryDirectory(prefix="seal-test-", ignore_cleanup_errors=True)
        self.addCleanup(tmp.cleanup)
        c = Case(f"{os.path.realpath(tmp.name)}/c", script, *args, **kw)
        self.addCleanup(sweep, c.name)
        self.addCleanup(lambda: self.assertEqual([], containers(c.name), "a container is left"))  # looks before sweep does
        return c

    def ended(self, c, why, exit=None, **more):
        e = c.run()
        self.assertEqual((why, exit), (e.why, e.exit), f"{e}\n{c.log}")
        for k, v in more.items():
            self.assertEqual(v, getattr(e, k), f"{e}\n{c.log}")
        return e


class View(Sealed):
    def test_it_sees_its_files_and_nothing_else_and_can_write_only_its_outputs(self):
        os.environ["SECRET_OF_OURS"] = "x"
        self.addCleanup(os.environ.pop, "SECRET_OF_OURS")
        c = self.case("""
            find /k/src /k/dep /k/in -type f | sort >$PIPE_OUT/seen
            for f in /k/src/new /k/dep/new /k/in/new /new /usr/new /var/tmp/new; do ! touch $f 2>/dev/null || echo "wrote $f"; done
            chmod 777 /k/src/a.txt 2>/dev/null && echo "changed a mode"
            echo cached >>$PIPE_CACHE/obj/x; touch $HOME/h $TMPDIR/t
            { id -un; pwd; hostname; env | cut -d= -f1 | sort | tr '\\n' ' '; echo; echo "$PATH"; ls /sys/class/net; } >$PIPE_OUT/me
            """, {"a.txt": "a"}, env={"LANG": "C.UTF-8", "TZ": "UTC", "PATH": "/nowhere", "PIPE_STEP": "s", "PIPE_MARK": "run-try"})
        os.makedirs(f"{c.tmp}/dep/first")
        os.makedirs(f"{c.tmp}/cache")
        with open(f"{c.tmp}/dep/first/lib", "w", encoding="ascii"):
            pass
        c.limits.caches = {"obj": f"{c.tmp}/cache"}
        self.ended(c, "exit", 0, left=0)
        self.assertEqual("", c.log)
        self.assertEqual(["/k/dep/first/lib", "/k/src/a.txt", "/k/src/run.sh"], c.read("out/seen").split())
        self.assertEqual("cached\n", c.read("cache/x"))
        user, folder, host, names, path, *net = c.read("out/me").splitlines()
        self.assertEqual(("/k/src", "kiln", ["lo"]), (folder, host, net))
        self.assertEqual("root" if os.getuid() == 0 else "kiln", user)
        self.assertNotIn("/nowhere", path)
        self.assertIn("PIPE_STEP", names)
        for name in ("SECRET_OF_OURS", "PIPE_MARK"):  # the mark is another one in every try, and could get into an output
            self.assertNotIn(name, names)
        s = os.stat(f"{c.tmp}/out/me")
        self.assertEqual((os.getuid(), os.getgid()), (s.st_uid, s.st_gid))

    def test_no_step_gets_a_network(self):
        with self.assertRaisesRegex(PipeError, "no step has a network in the build image"):
            self.case("exit 0", net=True).run()

    def test_the_settings_of_this_machines_docker_do_not_reach_it(self):
        config = tempfile.TemporaryDirectory()
        self.addCleanup(config.cleanup)
        with open(f"{config.name}/config.json", "w", encoding="ascii") as f:
            json.dump({"proxies": {"default": {"httpProxy": "http://proxy.invalid", "noProxy": "a.invalid"}}}, f)
        with mock.patch.dict(os.environ, DOCKER_CONFIG=config.name):
            c = self.case("env >$PIPE_OUT/env; ulimit -n >$PIPE_OUT/files")
            self.ended(c, "exit", 0)
        self.assertNotIn("proxy", c.read("out/env").lower())
        self.assertEqual("65536\n", c.read("out/files"))

    def test_its_container_is_in_the_slice_of_the_job(self):
        want = SEAL.parent[-1:]
        if not want:
            self.skipTest("this machine's Docker cannot do that")
        marker = f"98765{int.from_bytes(os.urandom(3))}"
        c = self.case(f"sleep {marker} & wait")
        t = threading.Thread(target=c.run)
        t.start()
        try:
            pid = wait(lambda: [p for p in processes(marker)])[0]
            with open(f"/proc/{pid}/cgroup", encoding="ascii") as f:
                self.assertRegex(f.read(), rf"/{re.escape(want[0])}/docker-[0-9a-f]+\.scope")
        finally:
            c.limits.stop.set()
            t.join()

    def test_the_report_keeps_what_the_step_said_and_gets_the_images_tools(self):
        c = self.case("""echo '{"message": "m", "facts": {"a": 1}}' >$PIPE_REPORT""")
        self.ended(c, "exit", 0)
        said = json.loads(c.read("report.json"))
        self.assertEqual(("m", 1), (said["message"], said["facts"]["a"]))
        self.assertEqual(SEAL.versions, said["facts"]["tools"])
        for tool in ("clang-cl", "lld", "rust-linux", "rust-windows", "rust-enshwick", "dotnet", "msvc-crt", "windows-sdk", "nsis", "node", "bun"):
            self.assertRegex(said["facts"]["tools"][tool], r"^\d+\.\d+", tool)
        c = self.case("printf '{torn' >$PIPE_REPORT")  # the engine says what is wrong with it
        self.ended(c, "exit", 0)
        self.assertEqual("{torn", c.read("report.json"))


class Undeclared(Sealed):
    def test_a_forgotten_file_is_named_in_the_log(self):
        c = self.case("cat a.txt docs/other.txt", {"a.txt": "a"})
        self.ended(c, "exit", 1, undeclared=())
        self.assertIn("seal: it could not read docs/other.txt: the repository has it, the step does not declare it", c.log)
        c = self.case("""printf '#include "kiln/x.h"\\n' >$TMPDIR/a.cpp; g++ -I native/include -c $TMPDIR/a.cpp -o $PIPE_OUT/a.o""")
        self.ended(c, "exit", 1)
        self.assertIn("it could not read kiln/x.h: the repository has native/include/kiln/x.h, which the step does not declare", c.log)

    def test_a_forgotten_submodule_is_named(self):
        c = self.case("cat third/party/lib/z.c", {"a.txt": "a"})
        self.ended(c, "exit", 1)
        self.assertIn("it could not read third/party/lib/z.c: the repository has third/party, the step does not declare it", c.log)
        c = self.case("ls third/party; cat third/party/lib/z.c", {"third/party/lib/z.c": "z"}, src=["run.sh"])
        self.ended(c, "exit", 0, undeclared=("third/party/lib/z.c",))
        c = self.case("cat third/party/lib/z.c", {"third/party/lib/z.c": "z", "a.txt": "a"}, src=["run.sh", "third/party"])
        self.ended(c, "exit", 0, undeclared=())

    def test_an_undeclared_file_of_an_input_folder_is_named(self):
        c = self.case("cat $PIPE_IN/game/ours $PIPE_IN/game/deep/other", {"a.txt": "a"}, src=["run.sh"])
        os.makedirs(f"{c.tmp}/in/game/deep")
        for name in ("ours", "deep/other"):
            with open(f"{c.tmp}/in/game/{name}", "w", encoding="ascii"):
                pass
        c.step = c.step._replace(inputs=(("game", ("ours",)),))
        self.ended(c, "exit", 0, undeclared=("game:deep/other",))

    def test_a_file_that_nobody_has_is_not_blamed_on_the_step(self):
        c = self.case("cat docs/never.txt", {"a.txt": "a"})
        self.ended(c, "exit", 1)
        self.assertNotIn("seal:", c.log)

    def test_with_everything_in_view_the_files_it_opens_are_known_for_certain(self):
        everything = {"a.txt": "a", "docs/other.txt": "o", "native/include/kiln/x.h": "", "sub/rust-toolchain.toml": ""}
        # by a child, from another folder, and the opening of a.txt is allowed; the last one is only looked at, not opened
        c = self.case("cat a.txt; (cd docs && python3 -c 'print(open(\"other.txt\").read())'); test -f native/include/kiln/x.h",
                      everything, src=["run.sh", "a.txt"])
        self.ended(c, "exit", 0, undeclared=("docs/other.txt",), left=0)
        c = self.case("cat docs/other.txt; exit 3", everything, src=["run.sh", "a.txt"])
        self.ended(c, "exit", 3, undeclared=())  # red for a reason of its own: said, but not made the verdict
        self.assertIn("seal: it also read, and does not declare: docs/other.txt", c.log)


class Image(Sealed):
    """The name says nothing about an image: what is in it does."""

    def made(self, change, *how):
        """The image after a program ran in it, under a name of its own."""
        name = f"kiln-seal-test-{os.urandom(4).hex()}"
        docker = seals.images().docker
        docker("run", "--name", name, "--network", "none", "--entrypoint", "sh", SEAL.image, "-c", change)
        docker("commit", "--change", 'ENTRYPOINT ["/usr/local/lib/kiln/enter"]', *how, name, name)
        docker("rm", name)
        self.addCleanup(docker, "image", "rm", name)
        return name

    def test_another_image_under_the_right_name_is_refused(self):
        image = seals.images()
        store = tempfile.TemporaryDirectory()
        self.addCleanup(store.cleanup)
        with mock.patch.object(image, "STORE", pathlib.Path(store.name)):
            names = [self.made("true"), self.made("touch /usr/lib/new"), self.made("mkdir /k; touch /k/new"), self.made("true", "--change", "ENV NO_STRIP=false")]
            with concurrent.futures.ThreadPoolExecutor(4) as pool:
                same, *other = pool.map(lambda n: image.verify(json.loads(image.docker("image", "inspect", n))[0]["Id"])["contents"], names)
            self.assertEqual(SEAL.digest, same)
            for what, got in zip(("a file more", "a file beside the mounted folders", "another setting"), other):
                self.assertNotEqual(SEAL.digest, got, what)
            with mock.patch.object(image, "tag", lambda _: names[1]):
                with self.assertRaisesRegex(PipeError, "is another one than built.toml says .*docker image rm"):
                    seals.Seal()
            with mock.patch.object(image, "tag", lambda _: names[0]):
                self.assertEqual(SEAL.digest, seals.Seal().digest)

    def test_an_image_that_is_not_ours_at_all(self):
        image = seals.images()
        with mock.patch.object(image, "verify", side_effect=image.ImageError("no such program")), mock.patch.object(image, "STORE", pathlib.Path("/nowhere")):
            with self.assertRaisesRegex(PipeError, "it cannot be read: no such program.*docker image rm"):
                seals.Seal()


class Ends(Sealed):
    """However a step ends, nothing of it is alive afterwards, and the engine knows why it ended."""

    def setUp(self):
        super().setUp()
        self.marker = f"98765{int.from_bytes(os.urandom(3))}"
        # two that try to stay: one in a session of its own, one whose parent has ended
        self.sleepers = f"setsid sleep {self.marker} & (sleep {self.marker} &) ; while [ $(ls /proc | grep -c '^[0-9]') -lt 5 ]; do sleep .05; done\n"
        self.addCleanup(lambda: self.assertEqual([], processes(self.marker), "a process is left"))

    def test_what_it_leaves_behind_is_counted_and_ended(self):
        c = self.case(self.sleepers + "exit 0")
        self.ended(c, "exit", 0, left=2)
        self.assertRegex(c.log, "enter: still at work [0-9]+ seconds after the step's command had ended: sleep, sleep")
        self.assertEqual([], processes(self.marker))

    def test_a_helper_that_ends_by_itself_is_waited_for(self):
        c = self.case("(sleep 1; echo whole >$PIPE_OUT/late) & exit 0")
        self.assertLess(self.ended(c, "exit", 0, left=0).wall_s, 8)
        self.assertEqual("whole\n", c.read("out/late"))

    def test_what_it_leaves_behind_while_it_is_traced(self):
        c = self.case(self.sleepers + "exit 0", {"a.txt": ""}, src=["run.sh"])
        self.ended(c, "exit", 0, left=2)
        self.assertLess(c.limits.limit_s, 61)

    def test_stopped(self):
        c = self.case(self.sleepers + "wait; sleep 50")
        t = threading.Thread(target=lambda: (wait(lambda: len(processes(self.marker)) > 1), c.limits.stop.set()))
        t.start()
        e = self.ended(c, "stopped")
        t.join()
        self.assertEqual([], processes(self.marker))
        self.assertLess(e.wall_s, 20)

    def test_stopped_before_the_container_is_there(self):
        c = self.case("sleep 50")
        c.limits.stop.set()
        self.assertLess(self.ended(c, "stopped").wall_s, 20)

    def test_longer_than_its_limit(self):
        self.ended(self.case(self.sleepers + "sleep 50", limit_s=2), "limit")
        self.assertEqual([], processes(self.marker))

    @unittest.skipUnless(os.environ.get("PIPE_TEST_KERNEL"), "PIPE_TEST_KERNEL=1 runs it: the kernel ends a process for memory, "
                                                             "and a machine shared with others may take that for its own shortage")
    def test_more_memory_than_its_limit(self):
        e = self.ended(self.case("python3 -c 'x = bytearray(400 << 20); print(len(x))'", ram_gb=0.2), "memory")
        self.assertGreater(e.peak_mb, 100)
        e = self.ended(self.case("python3 -c 'x = bytearray(400 << 20); print(len(x))'", ram_gb=1), "exit", 0)
        self.assertGreater(e.peak_mb, 390)
        self.assertGreater(e.cpu_s, 0)

    def test_a_crash_and_a_script_that_cannot_start(self):
        self.ended(self.case("kill -SEGV $$"), "signal", None, signal=int(signal.SIGSEGV))
        c = self.case("exit 0")
        os.chmod(f"{c.tmp}/src/run.sh", 0o644)
        self.ended(c, "exit", 126)
        self.assertIn("enter: cannot start /k/src/run.sh: Permission denied", c.log)

    def test_a_full_disk_is_not_the_steps_fault_and_nothing_made_on_it_counts(self):
        with mock.patch.object(seals, "FULL", 1 << 62):
            self.ended(self.case("exit 1"), "disk")
            self.ended(self.case("exit 0"), "disk")

    def test_docker_refuses_or_somebody_kills_the_container(self):
        other = object.__new__(seals.Seal)
        other.__dict__.update(SEAL.__dict__, image="kiln-build:never")
        c = self.case("exit 0")
        e = c.run(other)
        self.assertEqual("machinery", e.why)
        self.assertRegex(e.note, "(?i)no such image|unable to find image")
        c = self.case(self.sleepers + "sleep 50")

        def kill():
            ids = wait(lambda: len(processes(self.marker)) > 1 and containers(c.name))
            subprocess.run(["docker", "kill", *ids], check=True, stdout=subprocess.DEVNULL)
        t = threading.Thread(target=kill)
        t.start()
        e = self.ended(c, "machinery")
        t.join()
        self.assertIn("killed from outside", e.note)

    def test_docker_run_is_killed_and_docker_does_not_answer_for_a_while(self):
        """As when Docker's service is started again: nothing may go on before it is certain that the container has ended."""
        c = self.case(self.sleepers + "sleep 50")
        fake = tempfile.TemporaryDirectory()
        self.addCleanup(fake.cleanup)
        with open(f"{fake.name}/docker", "w", encoding="ascii") as f:
            f.write(f'''#!/bin/sh
                [ "$1" != ps ] || [ "$(ls {fake.name} | wc -l)" -gt 3 ] || {{ mktemp {fake.name}/XXXXXX; exit 1; }}
                PATH=${{PATH#*:}} exec docker "$@"\n''')
        os.chmod(f"{fake.name}/docker", 0o755)

        def kill():
            (box,) = wait(lambda: len(processes(self.marker)) > 1 and containers(c.name))
            subprocess.run(["docker", "pause", box], check=True, stdout=subprocess.DEVNULL)  # it cannot end by itself
            os.environ["PATH"] = f"{fake.name}:{path}"
            os.kill(int(processes(f"kiln-{c.name}-")[0]), signal.SIGKILL)
        path = os.environ["PATH"]
        self.addCleanup(os.environ.__setitem__, "PATH", path)
        t = threading.Thread(target=kill)
        t.start()
        e = self.ended(c, "machinery")
        t.join()
        os.environ["PATH"] = path
        self.assertEqual([], containers(c.name))
        self.assertGreater(len(os.listdir(fake.name)), 3, "it did not wait for Docker")
        self.assertTrue(e.note)

    def test_docker_hangs(self):
        with tempfile.TemporaryDirectory() as fake, mock.patch.multiple(seals, ASK_S=0.3, KILL_S=1):
            with open(f"{fake}/docker", "w", encoding="ascii") as f:
                f.write("#!/bin/sh\nexec sleep 30\n")
            os.chmod(f"{fake}/docker", 0o755)
            with mock.patch.dict(os.environ, PATH=f"{fake}:{os.environ['PATH']}"):
                began = time.monotonic()
                self.assertEqual([], seals.end_left("x"))
                self.assertIsNone(seals._end("name=x", patient=True))
                self.assertLess(time.monotonic() - began, 5)

    def engine_dies(self, with_docker_run):
        c = self.case(self.sleepers + "sleep 50")
        alive, run = f"{c.tmp}/alive", os.urandom(6).hex()
        code = f"""if 1:
            import sys; sys.path[:0] = [{PIPE!r}, {os.path.dirname(os.path.abspath(__file__))!r}]
            import threading, execute, seal, test_seal
            limits = execute.Limits(cores=1, ram_gb=1, limit_s=60, env={{"PIPE_MARK": "{run}-1"}}, caches={{}}, log={c.limits.log!r},
                                    tmp={c.limits.tmp!r}, home={c.limits.home!r}, report={c.limits.report!r}, stop=threading.Event(), alive={alive!r})
            view = execute.View({c.view.src!r}, {c.view.dep!r}, {c.view.inputs!r})
            seal.Seal().run_step(test_seal.Step({c.name!r}, ("run.sh",), ("run.sh",), "build"), view, {c.out!r}, limits)
            """
        p = subprocess.Popen([sys.executable, "-c", code])
        self.assertTrue(wait(lambda: len(processes(self.marker)) > 1), "the step never started")
        client = [int(x) for x in processes(f"kiln-{c.name}-")]
        self.assertEqual(1, len(client))
        self.assertEqual(containers(c.name), containers(run, "kiln.run"))
        self.assertFalse(free(alive), "nothing says that the step lives")
        # Frozen, so that it cannot end by itself in the moment between two looks
        subprocess.run(["docker", "pause", *containers(c.name)], check=True, stdout=subprocess.DEVNULL)
        p.kill()  # SIGKILL: it can clean up nothing
        p.wait()
        if with_docker_run:
            os.kill(client[0], signal.SIGKILL)
            self.assertEqual([], seals.end_left(run))
        else:
            self.assertFalse(free(alive), "the lock went with the engine, and the step still lives")
            subprocess.run(["docker", "unpause", *containers(c.name)], check=True, stdout=subprocess.DEVNULL)
            self.assertTrue(wait(lambda: free(alive)), "the step lives on without its engine")
        self.assertEqual([], processes(self.marker), "the lock was free, or the containers ended, before the step was")
        self.assertTrue(wait(lambda: not containers(c.name)))

    def test_the_engine_dies(self):
        self.engine_dies(with_docker_run=False)

    def test_the_engine_and_docker_run_die_together(self):
        self.engine_dies(with_docker_run=True)


    def test_the_lock_is_free_after_the_step(self):
        c = self.case("exit 0")
        c.limits.alive = f"{c.tmp}/alive"
        self.ended(c, "exit", 0)
        self.assertTrue(free(c.limits.alive))

    def test_what_a_killed_engine_left_is_ended_by_the_next_one_and_only_that(self):
        mine, other = os.urandom(6).hex(), os.urandom(6).hex()
        self.addCleanup(sweep, mine, "kiln.run")
        self.addCleanup(sweep, other, "kiln.run")
        stubborn(mine, self.marker)
        stubborn(other, self.marker + "1")
        self.assertEqual([], seals.end_left(mine))
        self.assertEqual([], containers(mine, "kiln.run"))
        self.assertEqual(1, len(containers(other, "kiln.run")))
        self.assertEqual([], seals.end_left(other))
        self.assertEqual([], processes(self.marker))


class Rust(Sealed):
    def test_the_folders_own_pin_then_the_part_then_nothing(self):
        parts = {k.removeprefix("rust-"): v for k, v in SEAL.versions.items() if k.startswith("rust-")}
        self.assertNotEqual(parts["linux"], parts["windows"])
        c = self.case("""
            export RUSTUP_TOOLCHAIN=1.0.0
            KILN_RUST=linux rustc --version
            KILN_RUST=windows cargo --version
            cd sub/deeper && KILN_RUST=linux rustc --version
            """, {"sub/rust-toolchain.toml": f'[toolchain]\nchannel = "{parts["enshwick"]}"\n', "sub/deeper/x": ""})
        self.ended(c, "exit", 0)
        self.assertEqual([parts["linux"], parts["windows"], parts["enshwick"]], re.findall(r"^(?:rustc|cargo) (\S+)", c.log, re.M))
        for script, files, words in (("cargo --version", {}, "which Rust?"), ("KILN_RUST=mac cargo --version", {}, "KILN_RUST=mac is no part"),
                                     ("cd sub; cargo build", {"sub/rust-toolchain.toml": '[toolchain]\nchannel = "1.2.3"\n'},
                                      "wants Rust 1.2.3, which this image does not have")):
            with self.subTest(script=script):
                c = self.case(script, files)
                self.ended(c, "exit", 2)
                self.assertIn(words, c.log)


if __name__ == "__main__":
    unittest.main()
