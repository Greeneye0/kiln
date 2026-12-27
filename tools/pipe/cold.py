# SPDX-License-Identifier: MIT
"""The proof from nothing: a commit that is already released is built and checked again with an empty store (`pipe run --cold`),
and every result is held against the one the release used. A difference means that a stored result was wrong, that a step reads
something it does not declare, or that it does not make the same thing twice."""
import os
import subprocess
import sys

import formats
import store as stores

SAME, ALIKE, DIFFERENT, UNKNOWN = "same", "alike", "different", "unknown"


def made(line, steps):
    """{step: the result the release used}, asked from the door."""
    answer = line.ask("made", steps=[s.name for s in steps]).get("made", {})
    return {k: formats.check_result(r) for k, r in answer.items() if r}


def compare(run, steps, before, store, shared, tool, scratch):
    """Writes one `cold` line for each step into the journal. Returns the steps that differ."""
    import execute
    differ = []
    for s in steps:
        now, old = run.result(s.name), before.get(s.name)
        if s.kind == "effect":
            continue
        if now is None or old is None:
            answer, text = UNKNOWN, "it has no result here" if now is None else "the release has no result of it"
        elif now["verdict"] != old["verdict"]:
            answer, text = DIFFERENT, f"{now['verdict']} here, {old['verdict']} in the release"
        elif now["digest"] == old["digest"]:
            answer, text = SAME, ""
        elif s.kind in ("check", "lab"):   # what a check leaves (a table of times, for example) may differ, its answer may not
            answer, text = SAME, "the same answer"
        elif not shared.fetch({o["sha256"]: o["size"] for o in old["outputs"]}):
            answer, text = UNKNOWN, "the release's files are no longer in the shared store"
        else:
            execute.make_away(scratch)
            ok = store.lay_out(old, f"{scratch}/release") and store.lay_out(now, f"{scratch}/cold")
            answer, text = _files(f"{scratch}/release", f"{scratch}/cold", tool, old, now) if ok else (UNKNOWN, "an output is gone from the store")
            execute.make_away(scratch)
        run.journal.write("cold", step=s.name, answer=answer, message=text)
        if answer == DIFFERENT:
            differ.append(s.name)
    return differ


def _files(a, b, tool, old, now):
    was, is_ = ({o["path"]: (o["mode"], o["sha256"]) for o in r["outputs"]} for r in (old, now))
    names = sorted(p for p in was.keys() | is_.keys() if was.get(p) != is_.get(p))
    if was.keys() == is_.keys() and os.path.exists(tool):   # signatures, time stamps and the like are not a difference
        r = subprocess.run([sys.executable, tool, a, b, "--show=5"], stdin=subprocess.DEVNULL, capture_output=True, text=True, errors="replace")
        if r.returncode == 0:
            return ALIKE, f"{len(names)} files differ only in what differs in every build"
    return DIFFERENT, ", ".join(names[:5]) + (f" and {len(names) - 5} more" if names[5:] else "")


def lighten(store, run, steps):
    """The run's own store is only needed for its logs from now on."""
    logs = {x["log"].removeprefix("sha256:") for s in steps for r in [run.result(s.name)] if r for x in [*r["tries"], r] if x["log"]}
    for a in os.scandir(f"{store.root}/blob"):
        for e in os.scandir(a.path):
            if e.name not in logs:
                stores.gone(e.path)
