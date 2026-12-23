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
            p = self.command(HERE.parent / "modelcook.py", *args, r, "--no-dispatch", "--update-manifest", "--jobs", jobs)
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
""")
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
