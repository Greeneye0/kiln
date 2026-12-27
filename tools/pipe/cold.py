# SPDX-License-Identifier: MIT
"""The proof from nothing: a commit that is already released is built and checked again with an empty store (`pipe run --cold`),
and every result is held against the one the release used. A difference means that a stored result was wrong, that a step reads
something it does not declare, or that it does not make the same thing twice.

--same-bytes asks for more: every file that a step made must be the release's to the last byte, also what a check made if it goes into the
release (the server image). What is only alike, or could not be held against it, is refused too."""
import os
import subprocess
import sys

import formats
import post
import store as stores

SAME, ALIKE, DIFFERENT, UNKNOWN = "same", "alike", "different", "unknown"
CHECKS = ("check", "lab")
LIST = "ingredients.txt"   # an output of this name: what a step took in that is not the same every day (pipeline/run/server-image.sh)


def made(line, steps):
    """{step: the result the release used}, asked from the door."""
    try:
        answer = line.ask("made", steps=[s.name for s in steps]).get("made", {})
    except post.Away as e:
        raise formats.infra(f"the proof needs the release's results, and the door did not give them: {e}") from None
    return {k: formats.check_result(r) for k, r in answer.items() if r}


def lists(steps, before, shared):
    """{step: the release's list of what it took in}: the step makes the same bytes only from the same things, and finds it as $PIPE_AGAIN."""
    out = {}
    for s in steps:
        if s.kind == "effect" or LIST not in s.out:
            continue
        release = before.get(s.name)
        item = release and next((o for o in release["outputs"] if o["path"] == LIST), None)
        if not item or not shared.fetch({item["sha256"]: item["size"]}):
            raise formats.infra(f"the release's {LIST} for {s.name} is missing: the same bytes cannot be asked for")
        out[s.name] = shared.store.get(item["sha256"])
    return out


def compare(run, steps, before, store, shared, tool, scratch, products=None):
    """Writes one `cold` line for each step into the journal. Returns the steps that differ. products: with --same-bytes, the names of the
    checks whose files go into the release; then every step that is not the same is returned."""
    import execute
    differ = []
    for s in steps:
        now, old = run.result(s.name), before.get(s.name)
        if s.kind == "effect":
            continue
        if now is None or old is None:
            answer, text = UNKNOWN, "it has no result here" if now is None else "the release has no result of it"
        elif products is not None and now["verdict"] == "INFRA":
            answer, text = UNKNOWN, ": ".join(["it could not be made here", *(t["message"] for t in now["tries"][-1:])])
        elif now["verdict"] != old["verdict"]:
            answer, text = DIFFERENT, f"{now['verdict']} here, {old['verdict']} in the release"
        elif now["digest"] == old["digest"]:
            answer, text = SAME, ""
        elif s.kind in CHECKS and s.name not in (products or ()):   # what a check leaves (a table of times, for example) may differ, its answer may not
            answer, text = SAME, "the same answer"
        elif s.kind in CHECKS:
            answer, text = _files(old, now)
        elif not shared.fetch({o["sha256"]: o["size"] for o in old["outputs"]}):
            answer, text = UNKNOWN, "the release's files are no longer in the shared store"
        else:
            execute.make_away(scratch)
            ok = store.lay_out(old, f"{scratch}/release") and store.lay_out(now, f"{scratch}/cold")
            answer, text = _files(old, now, tool, scratch) if ok else (UNKNOWN, "an output is gone from the store")
            execute.make_away(scratch)
        run.journal.write("cold", step=s.name, answer=answer, message=text)
        if answer == DIFFERENT or products is not None and answer != SAME:
            differ.append(s.name)
    return differ


def products(graph):
    """The checks whose files another step makes something of, or delivers."""
    return {d for s in graph.steps.values() if s.kind not in CHECKS for d in s.deps if graph.steps[d].kind in CHECKS}


def _files(old, now, tool=None, scratch=None):
    was, is_ = ({o["path"]: (o["mode"], o["sha256"]) for o in r["outputs"]} for r in (old, now))
    names = sorted(p for p in was.keys() | is_.keys() if was.get(p) != is_.get(p))
    if tool and was.keys() == is_.keys() and os.path.exists(tool):   # signatures, time stamps and the like are not a difference
        r = subprocess.run([sys.executable, tool, f"{scratch}/release", f"{scratch}/cold", "--show=5"], stdin=subprocess.DEVNULL, capture_output=True, text=True, errors="replace")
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
