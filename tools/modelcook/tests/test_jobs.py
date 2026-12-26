# SPDX-License-Identifier: MIT
"""Several models made side by side by helper processes (cook/pool.py, cook/helper.py), with the same files, assets.json, report, progress and error as
one after the other. Made-up game (tests/fakegame.py). The helpers are started the way Windows starts a process (a new interpreter that shares nothing),
which these tests run on any system; msvcrt and the priority class of Windows are not run here.

    python3 -m unittest discover -s tools/modelcook/tests -p test_jobs.py -v
"""
import contextlib
import io
import json
import os
import subprocess
import sys
import tempfile
import time
import unittest
from pathlib import Path
from unittest import mock

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
sys.path.insert(0, str(HERE.parent))

import fakegame as F  # noqa: E402
from cook import pool, recipe as R  # noqa: E402
from test_mesh_once import CUBES, GUIDS, MODELS, STEPS, Base, golem, look, snapshot  # noqa: E402


class SideBySide(Base):
    def cook(self, steps=STEPS, **kw):
        """(report, files, progress lines)"""
        said = []
        return (*super().cook(steps, say=said.append, **kw), said)

    def helpers_only(self):
        """While this is on, the cook itself cannot make a model: what succeeds was made by helpers."""
        return mock.patch.object(R.S, "model", side_effect=AssertionError("made by the cook, not by a helper"))

    def test_the_same_files_report_and_progress_as_one_after_the_other(self):
        one = self.cook(jobs=1)
        with self.helpers_only():
            three = self.cook(jobs=3)
        self.assertEqual(one[1], three[1])
        self.assertEqual(one[0], three[0])
        self.assertEqual(one[2], [f"modelcook: model {n} of {MODELS}" for n in range(1, MODELS + 1)])
        self.assertEqual(one[2], three[2])

    def test_a_mesh_with_more_looks_than_one_piece(self):
        steps = [look("a")] + [look(f"l{n}", guid=GUIDS[n], material="steel" if n % 2 else "brass") for n in range(1, 12)] + [look("d", CUBES, GUIDS[13])]
        one = self.cook(steps, jobs=1)
        with self.helpers_only(), mock.patch.object(pool, "CHUNK", 2):
            three = self.cook(steps, jobs=3)
        self.assertEqual((one[0], one[1]), (three[0], three[1]))
        self.assertEqual(pool.chunks([(0, 0, "a")] * 7 + [(0, 0, "b")], 3), [[0, 1, 2, 3, 4, 5, 6], [7]])
        with mock.patch.object(pool, "CHUNK", 2):
            self.assertEqual(pool.chunks([(0, 0, "a")] * 7 + [(0, 0, "b")], 3), [[0, 1, 2], [3, 4, 5], [6], [7]])

    def test_the_error_is_the_first_failing_steps_and_nothing_is_written(self):
        no_material = "99999999-0000-4000-8000-000000000099"
        cases = [
            # a model that fails, and after it a step that cannot even be read
            ([look("a"), golem("g1", material=no_material), look("d", CUBES, GUIDS[2], base="nope")], f"material {no_material} is not"),
            # only the step that cannot be read
            ([look("a"), golem("g1"), look("d", CUBES, GUIDS[2], base="nope")], "base 'nope' is not an input"),
            # two that fail: the first is said
            ([look("a"), look("d", CUBES, GUIDS[2], material=no_material), golem("g1", material="nosuch")], f"material {no_material} is not"),
        ]
        for steps, words in cases:
            said = []
            for jobs in (1, 3):
                r, mod = self.mod(steps + [STEPS[-1]])
                before = snapshot(mod)
                with self.assertRaises((R.S.StepError, R.RecipeError)) as e:
                    R.run(r, self.k, self.t, update_manifest=True, jobs=jobs)
                said.append((type(e.exception), str(e.exception)))
                self.assertEqual(snapshot(mod), before)
            self.assertIn(words, said[0][1])
            self.assertEqual(said[0], said[1])

    def fallback(self, patch):
        one = self.cook(jobs=1)
        err = io.StringIO()
        with patch, contextlib.redirect_stderr(err):
            other = self.cook(jobs=3)
        self.assertEqual((one[0], one[1], one[2]), (other[0], other[1], other[2]))
        return err.getvalue()

    def test_a_helper_that_cannot_be_started(self):
        said = self.fallback(mock.patch.object(pool.subprocess, "Popen", side_effect=OSError("no processes left")))
        self.assertEqual(said.count("modelcook: a helper process failed (OSError: no processes left)"), 1, said)

    def test_a_helper_that_ends_at_once(self):
        said = self.fallback(mock.patch.object(pool, "HELPER", self.root / "no-such-helper.py"))
        self.assertIn("modelcook: a helper process failed", said)

    def test_a_game_reader_that_cannot_be_handed_over(self):
        said = self.fallback(mock.patch.object(type(self.k), "__reduce__", side_effect=TypeError("not this one")))
        self.assertIn("modelcook: no helper processes (TypeError: not this one)", said)

    def odd_helper(self, first):
        """A helper.py whose first process does `first` once it was handed work; the others are the real one, and begin after that: on a
        busy machine they had made every model before the first one asked for work."""
        script, mark, busy = self.root / "odd.py", self.root / "odd.mark", self.root / "odd.busy"
        mark.unlink(missing_ok=True)
        busy.unlink(missing_ok=True)
        script.write_text(f"""import os, runpy, sys, time
try:
    os.close(os.open({str(mark)!r}, os.O_CREAT | os.O_EXCL | os.O_WRONLY))
except FileExistsError:
    end = time.monotonic() + 60
    while not os.path.exists({str(busy)!r}) and time.monotonic() < end:
        time.sleep(0.01)
    runpy.run_path({str(pool.HELPER)!r}, run_name="__main__")
else:
    sys.path.insert(0, {str(HERE.parent)!r})
    from cook import pool
    pool.serve = lambda messages, out: (messages(), messages(), open({str(busy)!r}, 'w').close(), {first})
    runpy.run_path({str(pool.HELPER)!r}, run_name="__main__")
""", encoding="utf-8")
        return mock.patch.object(pool, "HELPER", script)

    def ended(self):
        """Every helper this test starts, to look at after the cook."""
        procs, popen = [], subprocess.Popen
        self.addCleanup(lambda: [self.assertIsNotNone(p.poll(), "a helper still runs") for p in procs])

        def start(*a, **kw):
            procs.append(popen(*a, **kw))
            return procs[-1]

        return mock.patch.object(pool.subprocess, "Popen", side_effect=start), procs

    def test_a_helper_that_never_answers_is_ended_and_the_others_go_on(self):
        watch, procs = self.ended()
        # The cook waits from its own start on: a helper that a busy machine starts later than that has no work yet, and then all are given up
        t = time.monotonic()
        with watch, mock.patch.object(pool, "STUCK", 15.0), mock.patch.object(R.S, "model", wraps=R.S.model) as made:
            said = self.fallback(self.odd_helper("time.sleep(600)"))
        self.assertIn("modelcook: a helper process did not answer for 15 seconds: going on without it", said)
        self.assertLess(time.monotonic() - t, 120)
        self.assertEqual(len(procs), 3)
        self.assertLess(made.call_count, 2 * MODELS, "the other helpers' models are theirs")

    def test_no_helper_answers(self):
        watch, procs = self.ended()
        script = self.root / "silent.py"
        script.write_text("import time; time.sleep(600)")
        with watch, mock.patch.object(pool, "STUCK", 1.0):
            said = self.fallback(mock.patch.object(pool, "HELPER", script))
        self.assertIn("modelcook: the helper processes do not answer: one after the other from here", said)
        self.assertEqual(len(procs), 3)

    def test_a_helper_that_dies_at_its_work(self):
        with mock.patch.object(R.S, "model", wraps=R.S.model) as made:
            said = self.fallback(self.odd_helper("os._exit(9)"))
        self.assertEqual(said.count("modelcook: a helper process failed ("), 1, said)
        self.assertLess(made.call_count, 2 * MODELS, "the other helpers' models are theirs")

    def test_the_helpers_of_a_cook_that_is_killed_end(self):
        """Each holds a lock while it works, which goes with it (as the places of pool.Slots do)."""
        (self.root / "slowwork.py").write_text("""import os, time
from cook import pool


def work(folder):
    def piece(jobs):
        for n in jobs:
            print("locked", pool._lock(os.open(f"{folder}/held{n}", os.O_RDWR | os.O_CREAT)))
            yield n
            time.sleep(600)
    return piece
""", encoding="utf-8")
        driver = self.root / "killed.py"
        driver.write_text(f"""import sys, time
sys.path[:0] = {[str(self.root), str(HERE.parent), str(HERE.parent.parent / "kfc")]!r}
import slowwork
from cook import pool
farm = pool.Farm(slowwork.work, {str(self.root)!r}, [0, 1, 2, 3], [[0, 1], [2, 3]], 2)
print(farm.result(0), farm.result(2), flush=True)
time.sleep(600)
""", encoding="utf-8")

        def free(n):
            fd = os.open(self.root / f"held{n}", os.O_RDWR)
            try:
                return pool._lock(fd)
            finally:
                os.close(fd)

        with subprocess.Popen([sys.executable, "-I", str(driver)], stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True) as p:
            self.assertEqual(p.stdout.readline().strip(), "0 2")
            self.assertEqual([free(0), free(2)], [False, False])
            p.kill()
        until = time.monotonic() + 30
        while not (free(0) and free(2)):
            self.assertLess(time.monotonic(), until, "helpers outlive the cook")
            time.sleep(0.1)

    def command(self, script, *args, **env):
        return subprocess.run([sys.executable, "-I", str(script), *map(str, args)], capture_output=True, text=True, timeout=600,
                              env=dict(os.environ, KILN_OUT=str(self.root / "out"), **env))

    def test_the_command_under_isolated_python(self):
        """As the launcher starts it: `python -I`. Its helpers are new interpreters, which is also how Windows starts them."""
        exe = self.root / "client" / "enshrouded.exe"
        args = ["--game", self.root / "client", "--exe", exe, "recipe"]
        got = []
        for jobs in ("1", "3"):
            r, mod = self.mod()
            # --no-cache keeps the jobs=3 run exercising isolated-Python helper processes instead of hitting jobs=1's cache.
            p = self.command(HERE.parent / "modelcook.py", *args, r, "--no-dispatch", "--update-manifest", "--no-cache", "--jobs", jobs)
            self.assertEqual((p.returncode, p.stderr), (0, ""), p.stdout + p.stderr)
            got.append((p.stdout, snapshot(mod)))
        self.assertEqual(got[0], got[1])
        self.assertIn(f"modelcook: model {MODELS} of {MODELS}\n", got[0][0])

    def test_helpers_of_a_script_that_is_the_main_module(self):
        r, mod = self.mod()
        driver = self.root / "driver.py"
        driver.write_text(f"""import sys
sys.path[:0] = {[str(HERE), str(HERE.parent)]!r}
import fakegame
from cook import recipe, steps
from kfc.archive import Kfc


def no(*a, **kw):
    raise AssertionError("made by the cook, not by a helper")


steps.model = no
print(recipe.run({str(r)!r}, Kfc({str(self.root / "client")!r}), fakegame.types(), update_manifest=True, jobs=2)["ok"])
""", encoding="utf-8")
        p = self.command(driver)
        self.assertEqual((p.returncode, p.stdout.strip(), p.stderr), (0, "True", ""), p.stdout + p.stderr)

    def test_the_setting_must_be_a_number(self):
        r, _ = self.mod()
        args = ["--game", self.root / "client", "--exe", self.root / "client" / "enshrouded.exe", "recipe", r, "--no-dispatch"]
        p = self.command(HERE.parent / "modelcook.py", *args, KILN_COOK_JOBS="many")
        self.assertEqual(p.returncode, 2, p.stdout + p.stderr)
        self.assertIn("KILN_COOK_JOBS 'many'", p.stderr)
        p = self.command(HERE.parent / "modelcook.py", *args, "--jobs", "-1")
        self.assertEqual(p.returncode, 2, p.stdout + p.stderr)


class HowMany(unittest.TestCase):
    BIG = 100 << 20

    def plan(self, jobs=0, most=20, source=BIG, threads=16, free=64 << 30, folder=None):
        with tempfile.TemporaryDirectory() as d, mock.patch.object(pool, "threads", return_value=threads), mock.patch.object(pool, "free_memory", return_value=free):
            n, slots = pool.plan(jobs, most, source, slots=pool.Slots(folder or d))
            if slots and not folder:
                slots.release()
            return n if not folder else (n, slots)

    def test_half_the_threads_and_what_memory_holds(self):
        self.assertEqual(self.plan(), 8)
        self.assertEqual(self.plan(threads=4), 2)
        self.assertEqual(self.plan(threads=2), 0)
        self.assertEqual(self.plan(free=pool.RESERVE + 3 * pool.PER_HELPER), 3)
        self.assertEqual(self.plan(free=pool.RESERVE + pool.PER_HELPER), 0)
        self.assertEqual(self.plan(free=1 << 20), 0)
        self.assertEqual(self.plan(free=None), 0)

    def test_large_meshes_get_fewer_helpers(self):
        with tempfile.TemporaryDirectory() as d, mock.patch.object(pool, "threads", return_value=16), \
                mock.patch.object(pool, "free_memory", return_value=pool.RESERVE + (8 << 30)):
            for each, want in ((0, 8), (2 << 30, 4), (5 << 30, 0)):
                n, slots = pool.plan(0, 20, self.BIG, slots=pool.Slots(d), each=each)
                self.assertEqual(n, want)
                if slots:
                    slots.release()

    def test_a_mesh_is_measured_by_its_numbers(self):
        accessors = [{"count": 100, "type": "VEC3", "componentType": 5126}, {"count": 300, "type": "SCALAR", "componentType": 5123}]
        js = json.dumps({"accessors": accessors}).encode()
        with tempfile.TemporaryDirectory() as d:
            beside, glb, broken = Path(d, "a.gltf"), Path(d, "a.glb"), Path(d, "b.gltf")
            beside.write_bytes(js)  # its numbers are in a .bin
            glb.write_bytes(b"glTF" + bytes(8) + len(js).to_bytes(4, "little") + b"JSON" + js + bytes(1 << 20))  # and a picture
            broken.write_text("{")
            files = [str(x) for x in (beside, glb, broken, Path(d, "none.glb"))]
            self.assertEqual(list(R._mesh_bytes([((files, None), {}, 0)]).values()), [1800, 1800, 0, 0])

    def test_a_containers_limits(self):
        with tempfile.TemporaryDirectory() as d:
            root = Path(d)

            def put(name, text):
                (root / name).parent.mkdir(parents=True, exist_ok=True)
                (root / name).write_text(text)

            put("of", "0::/pod/server\n")
            put("pod/server/memory.max", "max\n")
            put("pod/server/memory.current", "100\n")
            put("pod/server/cpu.max", "max 100000\n")
            groups = pool._groups("memory", root, root / "of")
            self.assertEqual((pool._group_memory(groups), pool._group_threads(groups)), (None, None))
            put("pod/memory.max", f"{4 << 30}\n")
            put("pod/memory.current", f"{3 << 30}\n")
            put("pod/memory.stat", f"anon 5\ninactive_file {1 << 30}\nactive_file 0\n")
            put("pod/cpu.max", "250000 100000\n")
            self.assertEqual((pool._group_memory(groups), pool._group_threads(groups)), (2 << 30, 2))
            put("old", "7:cpu,cpuacct:/x\n5:memory:/docker/abc\n1:name=systemd:/x\n")  # the older kind, seen from in a container
            put("memory/memory.limit_in_bytes", "1000\n")
            put("memory/memory.usage_in_bytes", "400\n")
            put("cpu/cpu.cfs_quota_us", "-1\n")
            put("cpu/cpu.cfs_period_us", "100000\n")
            self.assertEqual(pool._group_memory(pool._groups("memory", root, root / "old")), 600)
            self.assertIsNone(pool._group_threads(pool._groups("cpu", root, root / "old")))
            self.assertEqual(pool._groups("memory", root, root / "nothing"), [])

    def test_the_memory_windows_still_promises(self):
        import ctypes

        def status(ref):
            ref._obj.available, ref._obj.available_page = 9 << 30, 3 << 30
            return 1

        windll = mock.Mock()
        windll.kernel32.GlobalMemoryStatusEx = status
        with mock.patch.object(pool.os, "name", "nt"), mock.patch.object(ctypes, "windll", windll, create=True):
            self.assertEqual(pool.free_memory(), 3 << 30)

    def test_none_for_a_small_cook(self):
        self.assertEqual(self.plan(most=1), 0)
        self.assertEqual(self.plan(source=1000), 0)

    def test_the_setting_wins(self):
        self.assertEqual(self.plan(jobs=1), 0)
        self.assertEqual(self.plan(jobs=12, threads=2, free=None, source=10), 12)
        self.assertEqual(self.plan(jobs=12, most=3), 3)

    def test_one_number_for_all_cooks_at_once(self):
        with tempfile.TemporaryDirectory() as d:
            with mock.patch.object(pool, "threads", return_value=16):
                first, a = self.plan(folder=d, free=pool.RESERVE + 5 * pool.PER_HELPER)
                second, b = self.plan(folder=d)
                third, c = self.plan(folder=d)
            self.assertEqual((first, second, third), (5, 3, 0))
            a.release()
            b.release()


if __name__ == "__main__":
    unittest.main()
