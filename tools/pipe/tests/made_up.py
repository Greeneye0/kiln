# SPDX-License-Identifier: MIT
"""Shared by the tests: a made-up repository in a temporary folder, and the engine started on it as a person would."""
import json
import os
import re
import subprocess
import sys
import tempfile
import textwrap
import unittest

PIPE = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
if PIPE not in sys.path:
    sys.path.insert(0, PIPE)

KILN = os.path.dirname(os.path.dirname(PIPE))
GIT = {"GIT_AUTHOR_NAME": "t", "GIT_AUTHOR_EMAIL": "t@example.invalid", "GIT_COMMITTER_NAME": "t",
       "GIT_COMMITTER_EMAIL": "t@example.invalid", "GIT_AUTHOR_DATE": "2026-01-02T03:04:05Z",
       "GIT_COMMITTER_DATE": "2026-01-02T03:04:05Z", "GIT_CONFIG_GLOBAL": "/dev/null", "GIT_CONFIG_SYSTEM": "/dev/null"}


def release_steps():
    """Kiln's pipeline/steps.toml without the parts that build the runtime, the Rust programs and a release: a made-up repository does not
    have their sources, and what is tested in one starts from a finished release. So its stages name no steps that make them."""
    with open(f"{os.path.dirname(os.path.dirname(PIPE))}/pipeline/steps.toml", encoding="utf-8") as f:
        parts = re.split(r"(?m)^(?=# ---- )", f.read())
    text = "".join(p for p in parts if not p.startswith(("# ---- the runtime:", "# ---- the Rust programs:", "# ---- a release:")))
    return re.sub(r'(?ms)^(\[stage\.[\w-]+\]\nwhy = "[^"]*"\n)(?:(?:steps|files) = \[[^\]]*\]\n)+', r"\1", text)


class MadeUp(unittest.TestCase):
    """self.repo is an empty git repository, self.home holds the store and the runs."""

    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory(prefix="pipe-test-", ignore_cleanup_errors=True)
        self.addCleanup(self._tmp.cleanup)
        self.home = os.path.realpath(self._tmp.name)
        self.repo = f"{self.home}/repo"
        self.store, self.runs = f"{self.home}/store", f"{self.home}/runs"
        os.makedirs(self.repo)
        self.git("init", "-q", "-b", "main")

    def git(self, *args):
        return subprocess.run(["git", "-C", self.repo, *args], check=True, capture_output=True, text=True,
                              env={**os.environ, **GIT}).stdout.strip()

    def write(self, path, text, mode=None):
        full = f"{self.repo}/{path}"
        os.makedirs(os.path.dirname(full), exist_ok=True)
        with open(full, "w", encoding="utf-8") as f:
            f.write(textwrap.dedent(text).lstrip("\n"))
        if mode or path.endswith(".sh"):
            os.chmod(full, mode or 0o755)

    def steps(self, text, settings='unnamed_paths = "off"'):
        """Steps that say nothing else get little memory, so that several fit beside each other into the share that these tests have when they
        are a step themselves; and a limit that ends a step which waits for something before the test gives up."""
        def small(m):
            return m[1] + "".join(f"{k} = {v}\n" for k, v in (("ram_gb", 0.25), ("limit_s", 50)) if not re.search(rf"(?m)^{k} ", m[2])) + m[2]
        text = re.sub(r"(?m)^(\[step\..*\]\n)((?:[^\[\n].*\n|\n)*)", small, textwrap.dedent(text))
        self.write("pipeline/steps.toml", f"schema = 1\n[settings]\n{settings}\n" + text)

    def commit(self, message="change"):
        self.git("add", "-A")
        self.git("commit", "-q", "--allow-empty", "-m", message)

    def env(self, **more):
        env = {k: v for k, v in os.environ.items() if not k.startswith(("PIPE_", "GIT_")) or k == "PIPE_SCOPES"}
        return {**env, **GIT, "PIPE_STORE": self.store, "PIPE_RUNS": self.runs, "PIPE_MACHINE": "box", "PIPE_CLASS": "test",
                "PIPE_SEAL": "test", "PIPE_RAM_GB": "16", "PIPE_SAMPLE": "0", **more}   # not what the machine has free just now: made-up steps use next to nothing

    def pipe(self, *args, want=None, timeout=200, cwd=None, **env):
        """Runs the command. want: the exit code it must have. timeout: only for one that hangs, a full machine is slow."""
        r = subprocess.run([sys.executable, f"{PIPE}/pipe", *args], cwd=cwd or self.repo, env=self.env(**env), text=True,
                           stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=timeout)
        if want is not None and r.returncode != want:
            self.fail(f"pipe {' '.join(args)} ended {r.returncode}, not {want}:\n{r.stdout}")
        return r

    def changed_pipe(self, change, *args, **env):
        """The same command with a line of Python run first: for what no step can bring about."""
        code = f"import sys, runpy; sys.path.insert(0, {PIPE!r}); import execute; {change}; sys.argv[0] = {PIPE + '/pipe'!r}; runpy.run_path(sys.argv[0], run_name='__main__')"
        return subprocess.run([sys.executable, "-c", code, *args], cwd=self.repo, env=self.env(**env), text=True, stdout=subprocess.PIPE,
                              stderr=subprocess.STDOUT, timeout=200)

    def result(self, step, run=None):
        """The result of a step in the newest run (or the one named)."""
        run = run or self.newest_run()
        with open(f"{self.runs}/{run}/steps/{step.replace('/', '~')}/result.json", encoding="utf-8") as f:
            return json.load(f)

    def newest_run(self, runs=None):
        runs = runs or self.runs  # a folder without a plan was never begun: its engine was killed before
        found = [n for n in os.listdir(runs) if os.path.exists(f"{runs}/{n}/plan.json")]
        return max(found, key=lambda n: os.stat(f"{runs}/{n}/plan.json").st_mtime_ns)


# A small build: a script step makes a header, g++ builds a program with it, and two checks, one of them a Python test.
STEPS = '''
[target.all]
why = "everything"
steps = ["unit", "says"]

[step.header]
run = "run/header.sh"
why = "value.h"
kind = "build"
src = ["src/value.txt"]
out = ["value.h"]

[step.prog]
run = "run/prog.sh"
why = "the program"
kind = "build"
src = ["src/*.cpp", "src/*.h"]
deps = ["header"]
out = ["bin/*"]

[step.says]
run = "run/says.sh 42"
why = "the program says 42"
kind = "check"
deps = ["prog"]

[step.unit]
run = "run/unit.sh"
why = "the unit tests"
kind = "check"
src = ["tests/*.py"]
'''


class SmallBuild(MadeUp):
    def setUp(self):
        super().setUp()
        self.write("src/value.txt", "42\n")
        self.write("src/main.cpp", '#include <cstdio>\n#include "value.h"\n#include "word.h"\nint main() { printf(WORD, VALUE); }\n')
        self.write("src/word.h", '#define WORD "%d\\n"\n')
        self.write("run/header.sh", '#!/bin/sh -e\necho "#define VALUE $(cat src/value.txt)" >"$PIPE_OUT/value.h"\n')
        self.write("run/prog.sh", '#!/bin/sh -e\nmkdir "$PIPE_OUT/bin"\ng++ -I"$PIPE_DEP/header" -Isrc src/main.cpp -o "$PIPE_OUT/bin/prog"\n')
        self.write("run/says.sh", '#!/bin/sh -e\ngot=$("$PIPE_DEP/prog/bin/prog")\necho "it says $got"\n[ "$got" = "$1" ]\n')
        self.write("run/unit.sh", '#!/bin/sh -e\nexec python3 -m unittest discover -s tests\n')
        self.write("tests/test_a.py", "import unittest\n\n\nclass A(unittest.TestCase):\n    def test_a(self):\n        self.assertEqual(4, 2 + 2)\n")
        self.write("docs/notes.md", "nobody reads this\n")
        self.steps(STEPS)
        self.commit("first")

    def one(self, script, fields="", name="x", kind="check", more=""):
        """A repository with one more step whose script is given, and the target `one`."""
        self.write(f"run/{name}.sh", "#!/bin/bash\n" + textwrap.dedent(script))
        self.steps(STEPS + f'\n[step.{name}]\nrun = "run/{name}.sh"\nwhy = "{name}"\nkind = "{kind}"\n{textwrap.dedent(fields)}\n{more}')


def alive(pid):
    try:
        with open(f"/proc/{pid}/stat", "rb") as f:
            return f.read().rpartition(b")")[2].split()[0] != b"Z"
    except (FileNotFoundError, ProcessLookupError):
        return False


def events(case, run=None):
    import formats
    return formats.Journal.read(f"{case.runs}/{run or case.newest_run()}/journal.jsonl")
