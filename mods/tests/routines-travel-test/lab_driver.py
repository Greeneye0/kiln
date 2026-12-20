#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
# The kiln.routines travel and jobs lab (since 1.0): the driver of mods/tests/routines-travel-test, a disposable server
# lab with the lab save and no client. The mod does run 1 by itself with its own lab bot player; this script waits for
# "routines-travel-test: RUN1 DONE", restarts the server with the lab's control shim (a clean stop, so the shutdown save
# runs, then a start of the same lab), waits for "RUN2 DONE" and writes the PASS/FAIL lines to $KILN_LAB_OUT/summary.txt.
# Exit 0: both runs done and no FAIL; 1: a FAIL or a run missing; 3: no FAIL in run 1 but no restart shim
# (KILN_LAB_CTL, hz1 labs only), so run 2 (the replay after a restart) was not run.
#
# From a Kiln worktree with this mod committed (or --dirty):
#   /mnt/Dongus/kiln-wave/tools/run lab <worktree> --on hz1 --name routines-travel --build \
#       --mod mods/tests/routines-travel-test --out /mnt/Dongus/kiln-wave/dev33/out/v1-routines/lab \
#       -- python3 -I mods/tests/routines-travel-test/lab_driver.py
# --on hz1: the restart shim exists there only. The lab engine deploys with policy "any" and a labPort (labbot.join).
import os
import subprocess
import sys
import time

MOD = "routines-travel-test"
lab_dir = os.environ["KILN_LAB_DIR"]
log = os.path.join(lab_dir, "kiln", "logs", "kiln.log")
out = os.environ.get("KILN_LAB_OUT") or os.getcwd()
ctl = os.environ.get("KILN_LAB_CTL")


def say(*a):
    print(time.strftime("[%H:%M:%S]"), *a, flush=True)


def text(since=None):
    """kiln.log from `since` (a mark: the file's inode and size), or all of it when the file is another one now."""
    try:
        st = os.stat(log)
        start = since[1] if since and since[0] == st.st_ino and st.st_size >= since[1] else 0
        with open(log, "rb") as f:
            f.seek(start)
            return f.read().decode("utf-8", "replace")
    except OSError:
        return ""


def mark_now():
    try:
        st = os.stat(log)
        return (st.st_ino, st.st_size)
    except OSError:
        return None


def wait(marker, seconds, since=None):
    end = time.time() + seconds
    while time.time() < end:
        t = text(since)
        if marker in t:
            return t
        time.sleep(5)
    return None


def lines(t):
    return [l.split(f"{MOD}: ", 1)[1] for l in t.splitlines() if f"{MOD}: PASS" in l or f"{MOD}: FAIL" in l or f"{MOD}: RUN" in l]


summary = []
say("waiting for run 1 (at most 40 min)")
t1 = wait(f"{MOD}: RUN1 DONE", 2400)
if t1 is None:
    say("run 1 did not finish")
    summary += lines(text()) + ["RUN1 MISSING"]
    rc = 1
else:
    summary += lines(t1)
    say("run 1:", summary[-1])
    if not ctl:
        say("no KILN_LAB_CTL (hz1 labs only): run 2, the replay after a restart, not run")
        summary.append("RUN2 NOT RUN: no restart shim")
        rc = 3
    else:
        mark = mark_now()
        say("restart:", subprocess.call([ctl, "restart"]))
        t2 = wait(f"{MOD}: RUN2 DONE", 900, mark)
        if t2 is None:
            say("run 2 did not finish")
            summary += lines(text(mark)) + ["RUN2 MISSING"]
            rc = 1
        else:
            summary += lines(t2)
            say("run 2:", summary[-1])
            rc = 0
if any(l.startswith("FAIL") for l in summary):
    rc = 1
os.makedirs(out, exist_ok=True)
with open(os.path.join(out, "summary.txt"), "w") as f:
    f.write("\n".join(summary) + "\n")
for l in summary:
    print(l)
say("rc", rc)
sys.exit(rc)
