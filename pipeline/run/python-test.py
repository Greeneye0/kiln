#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""One Python test file, started as a person starts it (python3 FILE), with its counts, skips and red tests in the report.

python-test.py [--python PROGRAM] [--git] [--short-tmp] FILE

--python: another interpreter (python3.14 for what packs with zstd). --git: in a copy of the sources that is a git checkout
with one commit, for tests that ask git which files there are. --short-tmp: a short name for TMPDIR, for tests that make a
socket there: its path may have 107 bytes at most.
"""
import collections
import json
import os
import runpy
import shutil
import subprocess
import sys
import types
import unittest

ran = []


class Result(unittest.TextTestResult):
    """Knows which tests really ran: Python's own count holds the skipped ones too, and not in every version."""

    def __init__(self, *a, **k):
        super().__init__(*a, **k)
        self.started, self.left_out = set(), set()

    def startTest(self, test):
        self.started.add(test.id())
        super().startTest(test)

    def addSkip(self, test, reason):
        self.left_out.add(test.id())
        super().addSkip(test, reason)


class Runner(unittest.TextTestRunner):
    resultclass = Result

    def run(self, test):
        r = super().run(test)
        ran.append(r)
        return r


class Main(unittest.TestProgram):
    """unittest.main() of the file under test, with the runner that keeps the result."""

    def runTests(self):
        self.testRunner = Runner(verbosity=self.verbosity, buffer=self.buffer)
        super().runTests()


def report(file):
    path = os.environ.get("PIPE_REPORT")
    if not path or not ran:
        return
    red = [(t, text) for r in ran for t, text in [*r.failures, *r.errors]] + [(t, "it passed, though it is marked as expected to fail")
                                                                             for r in ran for t in r.unexpectedSuccesses]
    why = collections.Counter(reason for r in ran for _, reason in r.skipped)
    out = {"tests": {"run": sum(len(r.started - r.left_out) for r in ran), "skipped": sum(why.values()), "why": dict(why)},
           "findings": [{"test": str(t), "file": file, "message": text.strip().splitlines()[-1][:600]} for t, text in red[:100]]}
    if red:
        out["message"] = f"{len(red)} of {out['tests']['run']} tests red: {str(red[0][0])[:200]}"
    elif why and not out["tests"]["run"]:
        out["message"] = f"every test was skipped: {why.most_common(1)[0][0][:200]}"
    elif why:   # execute.py LEFT_OUT: green, and the status says that it did not check everything
        others = f" and {len(why) - 1} other reason{'s' if len(why) > 2 else ''}" if len(why) > 1 else ""
        out["message"] = f"left out: {sum(why.values())} of {sum(why.values()) + out['tests']['run']} tests: {why.most_common(1)[0][0][:200]}{others}"
    with open(path, "w", encoding="utf-8") as f:
        json.dump(out, f)


def copies_are_writable():
    """The sources are read only here, and a person's are not: a test may change what it copies out of them with shutil."""
    def writable(real):
        def copy(src, dst, *, follow_symlinks=True):
            real(src, dst, follow_symlinks=follow_symlinks)
            if not os.path.islink(dst):
                os.chmod(dst, os.stat(dst).st_mode | 0o200)
        return copy
    shutil.copymode, shutil.copystat = writable(shutil.copymode), writable(shutil.copystat)


def checkout():
    """A copy of the sources that git knows."""
    to = f"{os.environ.get('TMPDIR', '/tmp')}/checkout"
    shutil.copytree(".", to, symlinks=True, copy_function=shutil.copy)
    git = ["git", "-C", to, "-c", "user.name=t", "-c", "user.email=t@example.invalid", "-c", "commit.gpgsign=false", "-c", "init.defaultBranch=main"]
    for words in (["init", "-q"], ["add", "-A", "-f"], ["commit", "-q", "-m", "the sources"]):
        subprocess.run([*git, *words], check=True)
    os.chdir(to)


def main(argv):
    python, words = None, []
    while argv and argv[0].startswith("--"):
        if argv[0] == "--python":
            python, argv = argv[1], argv[2:]
        elif argv[0] in ("--git", "--short-tmp"):
            words, argv = [*words, argv[0]], argv[1:]
        else:
            sys.exit(f"python-test.py: {argv[0]} is no option of it")
    if python:
        os.execvp(python, [python, "-B", os.path.abspath(__file__), *words, *argv])
    sys.dont_write_bytecode = True
    os.environ["PYTHONDONTWRITEBYTECODE"] = "1"
    if os.environ.get("TMPDIR"):  # where a test's own CMake build goes, which is else a folder of the repository
        os.environ.setdefault("KILN_OUT", f"{os.environ['TMPDIR']}/out")
    copies_are_writable()
    if "--git" in words:
        checkout()
    if "--short-tmp" in words:  # it goes when this program ends, whatever ends it
        os.environ["TMPDIR"] = f"/proc/{os.getpid()}/fd/{os.open(os.environ.get('TMPDIR', '/tmp'), os.O_RDONLY | os.O_DIRECTORY)}"
    file = argv[0]
    full = os.path.abspath(file)
    sys.argv = [full, *argv[1:]]
    sys.path[0] = os.path.dirname(full)
    unittest.main = Main
    code = 0
    try:
        names = runpy.run_path(full, run_name="__main__")
        if not ran and any(isinstance(v, type) and issubclass(v, unittest.TestCase) for v in names.values()):
            module = types.ModuleType(os.path.basename(full)[:-3])  # it has no main of its own
            module.__dict__.update(names)
            code = 0 if Runner(verbosity=1).run(unittest.defaultTestLoader.loadTestsFromModule(module)).wasSuccessful() else 1
    except SystemExit as e:
        code = e.code if isinstance(e.code, int) else 0 if e.code is None else (print(e.code, file=sys.stderr) or 1)
    finally:
        report(file)
    if not code and ran and not any(r.testsRun for r in ran):
        print(f"{file}: no test ran", file=sys.stderr)
        return 1
    return code


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
