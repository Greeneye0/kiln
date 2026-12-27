# SPDX-License-Identifier: MIT
"""The parallel parts of a native suite keep the first failure in launch order, including when a worker dies."""
import os
import subprocess
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]


class Parallel(unittest.TestCase):
    def parts(self, commands, cores=2):
        with tempfile.TemporaryDirectory() as d:
            return subprocess.run(["bash", "-c", "set -euo pipefail\n. native/core/tests/par.sh\n" + commands],
                                  cwd=ROOT, env={**os.environ, "TMPDIR": d, "PIPE_CORES": str(cores)},
                                  capture_output=True, text=True, timeout=10)

    def test_a_skip_cannot_hide_a_failed_compile(self):
        p = self.parts("""
            build() { echo before; (exit 19); echo unreachable; }
            par unavailable bash -c 'exit 77'
            par compile build
            par later bash -c 'echo after; exit 20'
            par_wait
        """)
        self.assertEqual(19, p.returncode, p)
        self.assertNotIn("unreachable", p.stdout)
        self.assertLess(p.stdout.index("before"), p.stdout.index("after"))
        self.assertIn("first red: compile (exit 19)", p.stdout)

    def test_a_killed_worker_releases_the_only_place(self):
        p = self.parts("""
            par killed sleep 2
            kill -KILL "${_par_pid[0]}"
            par next echo ran
            par_wait
        """, 1)
        self.assertEqual(137, p.returncode, p)
        self.assertIn("ran", p.stdout)
        self.assertIn("first red: killed (exit 137)", p.stdout)

    def test_already_finished_parts_and_a_second_batch(self):
        p = self.parts("""
            for n in {1..64}; do par "$n" echo "$n"; done
            par_wait
            par last echo last
            par_wait
        """, 4)
        self.assertEqual(0, p.returncode, p)
        self.assertEqual([str(i) for i in range(1, 65)] + ["last"], p.stdout.splitlines())


if __name__ == "__main__":
    unittest.main()
