#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""How often is one commit built when several labs want it at once? Three deploys started together with KILN_BUILD_FROM=pipe, then one more
when the commit is built. The server folders are made up and hold no game: this counts builds, and measures the time until a server
could be started. For a machine with Docker; the store and the runs are the user's own (PIPE_STORE, PIPE_RUNS).

    deploys-proof.py [REPORT]"""
import collections
import concurrent.futures
import glob
import hashlib
import json
import os
import subprocess
import sys
import tempfile
import time

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
RUNS = os.environ.get("PIPE_RUNS") or os.path.expanduser("~/kiln-runs")


def deploy(top, n):
    server = f"{top}/server{n}"
    os.makedirs(server)
    open(f"{server}/enshrouded_server.exe", "w").close()
    began = time.monotonic()
    r = subprocess.run([f"{REPO}/tools/deploy-server.sh", server, "--policy", "any"], text=True, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                       env={**os.environ, "KILN_BUILD_FROM": "pipe", "KILN_NO_BOOT_SNAPSHOT": "1", "KILN_OUT": f"{top}/out{n}"})
    said = {"deploy": n, "exit": r.returncode, "seconds": round(time.monotonic() - began, 1), "followed another": "does this already" in r.stdout}
    if r.returncode == 0:
        files = sorted(os.path.relpath(os.path.join(b, f), server) for b, _, fs in os.walk(server) for f in fs)
        said["files"] = len(files)
        with open(f"{server}/kiln/kiln-core.dll", "rb") as f:
            said["core"] = hashlib.file_digest(f, "sha256").hexdigest()[:12]
    else:
        said["end of its log"] = r.stdout[-3000:]
    print({k: v for k, v in said.items() if k != "end of its log"}, said.get("end of its log", ""), sep="\n" if r.returncode else " ", flush=True)
    return said


def starts(before):
    """{step: how often one was started} in the runs that are not in before."""
    found = collections.Counter()
    for p in set(glob.glob(f"{RUNS}/*/journal.jsonl")) - before:
        with open(p, encoding="utf-8") as f:
            found.update(e["step"] for e in map(json.loads, f) if e["ev"] == "start")
    return dict(sorted(found.items()))


def main(report=None):
    wrong = []
    with tempfile.TemporaryDirectory(prefix="deploys-", dir=os.environ.get("KILN_OUT")) as top, concurrent.futures.ThreadPoolExecutor(3) as pool:
        before = set(glob.glob(f"{RUNS}/*/journal.jsonl"))
        three = list(pool.map(lambda n: deploy(top, n), (1, 2, 3)))
        built = starts(before)
        print("steps started for the three:", built or "none, the store had them all", flush=True)
        four = deploy(top, 4)
        again = {s: n - built.get(s, 0) for s, n in starts(before).items() if n != built.get(s, 0)}
    wrong += [f"deploy {d['deploy']} ended {d['exit']}" for d in (*three, four) if d["exit"]]
    wrong += [f"{s} was started {n} times" for s, n in built.items() if n > 1]
    wrong += [f"{s} was started again for a commit that is built" for s in again]
    if not wrong and len({(d["files"], d["core"]) for d in (*three, four)}) > 1:
        wrong.append("the four deploys are not the same")
    if report:
        with open(report, "w", encoding="utf-8") as f:
            f.write(json.dumps({"deploys": [*three, four], "steps started": built, "wrong": wrong}, indent=1) + "\n")
    print("deploys-proof:", "; ".join(wrong) or f"one build for three deploys; {four['seconds']} s for a commit that is built")
    return 1 if wrong else 0


if __name__ == "__main__":
    sys.exit(main(*sys.argv[1:]))
