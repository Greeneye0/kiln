#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Runs one of the repository's rule scripts and says what it found.

rule.py [--find REGEX] [--warn REGEX] [--message REGEX] SCRIPT [ARGUMENT…]

Exit 0 of the script passes, 1 is a finding. Everything else, a Python traceback too, means that the rule could not run:
BROKEN, never a red rule. $PIPE_DEP in an argument is the folder of the dependencies' outputs.
--find: which lines of the output are findings (default: all but the last). --message: the line that says what is wrong (default: the
last). --warn: lines that are shown although the rule passed.
"""
import json
import os
import re
import subprocess
import sys

PLACE = re.compile(r"(?:^|[\s(])((?:[\w.+-]+/)+[\w.+-]+\.\w+)(?::(\d+))?")


def finding(line):
    f = {"message": line.strip()[:600]}
    m = PLACE.search(line)
    if m and os.path.exists(m[1]):
        f["file"] = m[1]
        if m[2]:
            f["line"] = int(m[2])
    return f


def main(argv):
    rules = {"--find": None, "--warn": None, "--message": None}
    while argv and argv[0] in rules:
        rules[argv[0]], argv = re.compile(argv[1]), argv[2:]
    find, warn, says = rules.values()
    argv = [a.replace("$PIPE_DEP", os.environ.get("PIPE_DEP", "")) for a in argv]
    words = [sys.executable, "-I", "-B", *argv] if argv[0].endswith(".py") else argv
    r = subprocess.run(words, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, stdin=subprocess.DEVNULL)
    text = r.stdout.decode(errors="replace")
    sys.stdout.write(text)
    lines = [x for x in text.splitlines() if x.strip()]
    last = lines[-1] if lines else "it printed nothing"
    report = {}
    if r.returncode not in (0, 1) or (r.returncode and "\nTraceback (most recent call last)" in "\n" + text):
        report = {"verdict": "BROKEN", "message": f"the rule could not run (exit {r.returncode}): {last[:300]}"}
    elif r.returncode:
        hits = [x for x in lines if find.search(x)] if find else lines[:-1]
        said = next((x for x in lines if says and says.search(x)), last)
        report = {"message": said[:300], "findings": [finding(x) for x in (hits or [last])[:200]]}
    elif warn and any(warn.search(x) for x in lines):
        hits = [x for x in lines if warn.search(x)]
        report = {"message": f"{len(hits)} warnings: {hits[0].strip()[:200]}"}
    if os.environ.get("PIPE_REPORT") and report:
        with open(os.environ["PIPE_REPORT"], "w", encoding="utf-8") as f:
            json.dump(report, f)
    return r.returncode


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
