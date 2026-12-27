#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Runs a generator for `pipe fix`: generate.py [--clear PATTERN] SCRIPT [ARGUMENT…]

It writes into a copy of the sources, never into the working tree. What matches the patterns of the check's `fixes` goes to
$PIPE_OUT; pipe puts those files in place. --clear: generated files that go before it starts, for a generator that refuses when
one of them is no longer made. $PIPE_DEP in an argument is the folder of the dependencies' outputs.
"""
import glob
import os
import shutil
import subprocess
import sys


def found(pattern, tree):
    return [p for p in glob.glob(pattern, root_dir=tree, recursive=True, include_hidden=True) if os.path.isfile(f"{tree}/{p}")]


def main(argv):
    clear = []
    while argv[0] == "--clear":
        clear, argv = [*clear, argv[1]], argv[2:]
    out, patterns = os.environ["PIPE_OUT"], os.environ["PIPE_OUT_PATTERNS"].split("\n")
    tree = f"{os.environ['TMPDIR']}/tree"
    shutil.copytree(".", tree, symlinks=True, copy_function=shutil.copy)
    for base, _, files in os.walk(tree):  # the view is read only
        for p in [base, *(os.path.join(base, n) for n in files)]:
            if not os.path.islink(p):
                os.chmod(p, os.stat(p).st_mode | 0o200)
    for p in {p for x in clear for p in found(x, tree)}:
        os.unlink(f"{tree}/{p}")
    argv = [a.replace("$PIPE_DEP", os.environ.get("PIPE_DEP", "")) for a in argv]
    words = [sys.executable, "-I", "-B", *argv] if argv[0].endswith(".py") else argv
    code = subprocess.run(words, cwd=tree, stdin=subprocess.DEVNULL).returncode
    if code:
        print(f"{argv[0]} ended with {code}: nothing is written", file=sys.stderr)
        return code
    for p in sorted({p for x in patterns for p in found(x, tree)}):
        os.makedirs(os.path.dirname(f"{out}/{p}"), exist_ok=True)
        shutil.copy(f"{tree}/{p}", f"{out}/{p}")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
