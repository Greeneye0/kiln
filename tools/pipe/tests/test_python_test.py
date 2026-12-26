# SPDX-License-Identifier: MIT
"""pipeline/run/python-test.py: a Python test file with its counts in the report, on made-up test files."""
import json
import os
import subprocess
import sys

from tests.made_up import PIPE, MadeUp

RUN = f"{os.path.dirname(os.path.dirname(PIPE))}/pipeline/run/python-test.py"
HEAD = "import os, socket, tempfile, unittest\n\n\nclass T(unittest.TestCase):\n"


class PythonTest(MadeUp):
    def ran(self, body, *words):
        """(exit, the report, what it printed) of a test file with these methods, in a folder with a long name for TMPDIR."""
        self.write("tests/test_x.py", HEAD + body)
        tmp, report = f"{self.home}/{'a-long-name/' * 9}tmp", f"{self.home}/report.json"
        os.makedirs(tmp, exist_ok=True)
        r = subprocess.run([sys.executable, RUN, *words, "tests/test_x.py"], cwd=self.repo, env={**os.environ, "TMPDIR": tmp, "PIPE_REPORT": report},
                           stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, timeout=60)
        with open(report, encoding="utf-8") as f:
            return r.returncode, json.load(f), r.stdout + str(os.listdir(tmp))

    def test_counts_skips_and_the_red_test(self):
        code, said, out = self.ran('    def test_a(self):\n        pass\n\n    def test_b(self):\n        self.assertEqual(1, 2)\n\n'
                                   '    def test_c(self):\n        self.skipTest("no game")\n')
        self.assertEqual((1, {"run": 2, "skipped": 1, "why": {"no game": 1}}), (code, said["tests"]), out)
        self.assertIn("AssertionError: 1 != 2", said["findings"][0]["message"])
        code, said, out = self.ran('    def test_c(self):\n        self.skipTest("no game")\n')
        self.assertEqual((0, "every test was skipped: no game"), (code, said["message"]), out)   # 0 tests: the engine makes it UNSURE
        code, said, out = self.ran('    def test_a(self):\n        pass\n\n' + "".join(f'    def test_{n}(self):\n        self.skipTest("{w}")\n' for n, w in (("b1", "no chip"), ("b2", "no game"), ("b3", "no game"))))
        self.assertEqual((0, "left out: 3 of 4 tests: no game and 1 other reason"), (code, said["message"]), out)
        self.assertNotIn("message", self.ran("    def test_a(self):\n        pass\n")[1])

    def test_a_socket_in_a_folder_with_a_long_name(self):
        body = ('    def test_a(self):\n        with tempfile.TemporaryDirectory() as d, socket.socket(socket.AF_UNIX) as s:\n'
                '            s.bind(f"{d}/s.sock")\n            self.assertTrue(os.path.exists(f"{d}/s.sock"))\n')
        code, said, out = self.ran(body)
        self.assertEqual((1, "OSError: AF_UNIX path too long"), (code, said["findings"][0]["message"]), out)
        code, said, out = self.ran(body, "--short-tmp")
        self.assertEqual((0, 1), (code, said["tests"]["run"]), out)
        self.assertTrue(out.endswith("[]"), out)

    def test_what_is_copied_out_of_the_read_only_sources_may_be_changed(self):
        self.write("data/a/x.json", "1", mode=0o444)
        for d in ("data/a", "data"):
            os.chmod(f"{self.repo}/{d}", 0o555)
            self.addCleanup(os.chmod, f"{self.repo}/{d}", 0o755)
        body = ('    def test_a(self):\n        import shutil\n        with tempfile.TemporaryDirectory() as d:\n            shutil.copytree("data", f"{d}/data")\n'
                '            shutil.copy("data/a/x.json", f"{d}/data/a/y.json")\n            for n in "xyz":\n                with open(f"{d}/data/a/{n}.json", "w") as f:\n'
                '                    f.write("2")\n')
        code, said, out = self.ran(body)
        self.assertEqual((0, 1), (code, said["tests"]["run"]), out)


if __name__ == "__main__":
    import unittest
    unittest.main()
