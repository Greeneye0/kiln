# SPDX-License-Identifier: MIT
"""Has this very release folder been checked as a whole? `pipe run release:VERSION` takes a folder only if a green run of release-checks and
one of release-gate are known that saw exactly its content, with no check and no lab left out; one run may have done both. A run says so itself:
the key of every step is worked out again from the run's commit and the hashes of the folder's files as they are now. One changed byte gives
another key, a check that never ran has none."""
import contextlib
import json
import os
import subprocess
import tempfile

import catalogue
import formats
import graph as graphs
import keys
import release
import report
import runs as runs_
from formats import PipeError

WHOLE = ("release-checks", "release-gate")   # what looks at a finished folder


def made_it(steps):
    """Did a run with these steps (its plan's, or its rows) make the folder that it looked at?"""
    return any(s["kind"] in ("pack", "effect") for s in steps)


def again(steps, tree, folders, rows, who):
    """Every key once more, by hashing alone. steps: dependencies first; rows: {step: its row in a receipt}; who: what has the rows, for the
    messages. -> (what is wrong, the steps whose key could not be worked out since a value of a machine is in it)"""
    bad, untold, digests, rows = [], [], {}, dict(rows)
    for s in steps:
        row = rows.pop(s.name, None)
        if row is None:
            bad.append(f"{s.name}: the commit has this {'check' if s.kind == 'check' else 'step'}, {who} does not")
        elif [d for d in s.deps if d not in digests]:
            bad.append(f"{s.name}: what it depends on is not in {who}")
        elif {d for d, _ in s.takes} - set(row["takes"]):
            bad.append(f"{s.name}: {who} does not say what it took of {min({d for d, _ in s.takes} - set(row['takes']))}")
        else:
            digests[s.name] = row["digest"]
            if row["env"] is None:
                untold.append(s.name)
            else:
                part = {d: row["takes"][d] for d, _ in s.takes}
                key = keys.key_of(keys.material(s, tree, folders, {**digests, **part}, image=keys.keyed(row["image"]), env=row["env"]))
                if key != row["key"]:
                    bad.append(f"{s.name}: its inputs give the key {key[:12]}, {who} says {row['key'][:12]}")
                if any(row["env"].get(name) for name in release.TEST_KEYS):   # its data file may have lost them since: the folder is the same
                    bad.append(f"{s.name}: it was held against keys made for a test, and such a build never goes out")
            if row["verdict"] != "PASS" and not row["accepted"]:
                bad.append(f"{s.name}: it is {row['verdict']}, and nobody accepted that")
    return bad + [f"{name}: {who} has it, the commit does not" for name in rows], untold


def row(r, kind, env, accepted, takes):
    """One step as a receipt lists it. takes: {dep: digest} where it reads only a part of what that one left (deps = ["STEP:bin/*"])."""
    return {"step": r["step"], "kind": kind, "key": r["key"], "digest": r["digest"], "takes": takes, "verdict": r["verdict"], "class": r["class"], "image": r["image"],
            "env": env, "began": r["began"], "wall_s": r["wall_s"],
            "built": r["reused_from"] is None, "reused_from": r["reused_from"] and {k: r["reused_from"][k] for k in ("commit", "began", "machine")},
            "accepted": accepted and {"reason": accepted["reason"], "by": accepted["by"]}}


def public(row):
    """The same for everybody's eyes: who accepted something stays in the run, and an environment with a path of the machine in it is left
    out, so that `pipe prove` says that this key is taken as said."""
    env, by = row["env"], row["accepted"]
    own = any(isinstance(v, str) and v.startswith("/") and v != release.SEALED_HOME for v in (env or {}).values())
    return {**row, "env": None if own else env, "accepted": by and {**by, "by": by["by"] if by["by"] == release.BY_DATA else "a person, with pipe accept"}}


def material(store, key):
    """What a key was made of, if this machine's store has it."""
    data = store.read(key)
    return json.loads(data) if data else None


def rows_of(run, store, steps=(), values=None):
    """{step: row} of a run that has ended. steps: those of its commit's graph. Its environment is what the store of this machine says, else what a release's data file gives these
    steps (values: release.build_values), else None."""
    out, of, takes = {}, {s.name: s.env for s in steps}, {s.name: s for s in steps if s.takes}
    accepted = {(e["step"], e["key"]): e for e in run.events() if e["ev"] == "accept"}   # the door brings the journal, not accept.jsonl
    for s in report.state(run)["steps"]:
        r = run.result(s["step"])
        if r:
            m = material(store, r["key"])
            names = of.get(s["step"], None if values is None else ())
            env = m["env"] if m else {n: (values or {})[n] for n in names} if names is not None and set(names) <= set(values or ()) else None
            left = {d: run.result(d) for d, _ in takes[s["step"]].takes} if s["step"] in takes else {}
            part = {d: keys.part(takes[s["step"]], d, x)["digest"] for d, x in left.items() if x}
            out[s["step"]] = row(r, s["kind"], env, s.get("accepted") or accepted.get((s["step"], r["key"])), part)
    return out


def stored(store, rows):
    """What this store still has of these steps, read again: (what is wrong, files read, steps that are not in it any more)."""
    bad, read, absent = [], 0, 0
    for r in rows:
        kept = store.result(r["step"], r["key"])
        if kept is None:
            absent += 1
        elif kept["digest"] != r["digest"] or formats.outputs_digest(kept["outputs"]) != r["digest"]:
            bad.append(f"{r['step']}: the store has other outputs of it than the receipt says")
        else:
            lost = [o["path"] for o in kept["outputs"] if store.get(o["sha256"]) is None]
            read += len(kept["outputs"]) - len(lost)
            bad += [f"{r['step']}: {p} is damaged in the store, or gone" for p in lost]
    return bad, read, absent


BY_KEY = "[[accept]] with this step's key in the release's data file"


def accepts(tree):
    """The [[accept]] tables of the release that a commit is made for."""
    version = release.newest(tree.files)
    return release.parse_data(tree.read(release.data_path(version)).decode("utf-8", "replace"), version)["accept"] if version else []


def runs_in(places):
    """[(run, whether a door brought it)]. places: the folder of this machine's own runs, then those where a door keeps the runs of other machines"""
    return [(r, i > 0) for i, place in enumerate(places) for r in runs_.Runs(place).all()]


def refused(plan, brought, ends=(0,)):
    """Why a run that a door brought does not count for a release, or "". Its journal is what another machine says; `door` in plan.json is what the door says.
    ends: the exits that count"""
    door = plan.get("door")
    if door is None:
        return "its door says nothing about it: whether it was a run for a release, and how it ended" if brought else ""
    if door.get("trust") != "release":
        return "it was no run for a release, so it may have used what any other run left in the shared store"
    if door.get("exit") not in ends:
        return "its door " + ("has not ended it" if door.get("exit") is None else f"ended it with {door['exit']}")
    return ""


def excused(run, steps, lines=None):
    """[{"step", "verdict", "reason", "by"}]: what was red or unsure in a run, and who says that it counts all the same: a person who accepted it, the release's
    data file, or the quarantine; "" when nobody does. steps: those of report.state. lines: {(step, key): reason} of the [[accept]] that this checkout has for
    red steps of the full check; `by` is BY_KEY then"""
    said = {(e["step"], e["key"]): e for e in run.events() if e["ev"] == "accept"}   # the door brings the journal, not accept.jsonl
    def who(s):
        mine = (lines or {}).get((s["step"], s["key"])) if s["verdict"] == "FAIL" else None
        return {"reason": mine, "by": BY_KEY} if mine else s.get("accepted") or said.get((s["step"], s["key"])) or {"reason": "", "by": ""}
    red = [(s, who(s)) for s in steps if s["state"] == "ended" and s["verdict"] != "PASS"]
    return [{"step": s["step"], "verdict": s["verdict"], "reason": by["reason"], "by": by["by"]} for s, by in red]


def find(l, built, store, places, scratch):
    """The newest whole green run of each of WHOLE on exactly the files of the release folder: [{"run", "target", "commit", "steps": [rows]}],
    one alone when one run has it all. Raises, with what the runs that came nearest lack. places: the folders with runs, of this machine and
    of the door."""
    folder, git, seen = l.folders["release"], ["git", "-C", l.tree.repo], {}
    folder.hash(sorted(folder.files))
    here = accepts(l.tree)

    def within(old, new):
        return subprocess.run([*git, "merge-base", "--is-ancestor", old, new], capture_output=True, env=l.tree.env).returncode == 0

    def at(commit):
        """(tree, graph, environment) of a commit, with the folder as it is now"""
        if commit not in seen:
            tree = keys.Tree.at(l.tree.repo, commit, f"{scratch}/{commit[:12]}")
            version = release.newest(tree.files)
            data = release.parse_data(tree.read(release.data_path(version)).decode("utf-8", "replace"), version) if version else {"build": {}}
            seen[commit] = tree, graphs.load(tree, {"release": folder}), release.build_values(data) if data["build"] else None, accepts(tree)
        return seen[commit]

    def lacks(run, brought, p, target, now):
        """Why this run does not count, or "" and its rows. now: the steps that target has in this checkout"""
        names = {s["step"] for s in p["steps"]}
        left_out = sorted(now - names)
        if left_out:
            return f"it left out {left_out[0]}{f' and {len(left_out) - 1} more' if left_out[1:] else ''}", None
        if refused(p, brought):
            return refused(p, brought), None
        if p["dirty"]:
            return "it looked at a checkout with changes that are in no commit", None
        answer = report.state(run)["answer"]
        if answer not in ("PASS", "ACCEPTED"):
            return f"its answer is {answer}", None
        if not (within(built, p["commit"]) and within(p["commit"], l.tree.commit)):
            return f"its commit {p['commit'][:12]} is not one between the build ({built[:12]}) and this checkout", None
        tree, graph, values, then = at(p["commit"])
        whole = p["target"] in graph.targets and p["target"] != target   # a run that made the folder too: every step that made it counts
        if whole and made_it(p["steps"]) and p.get("trust") != "release":
            return "it made the folder with what any run on that machine may have left in its store, not in the lane of releases (PIPE_TRUST=release, as the door sets it)", None
        steps = graph.wanted(p["target"] if whole else target)
        if whole and any("KILN_LAUNCHER_RELEASED" in s.env for s in steps):
            version = release.newest(tree.files)
            if not version or p.get("publishing") != version:
                return "the launchers were built for a rehearsal, without --for VERSION", None
            data = release.parse_data(tree.read(release.data_path(version)).decode("utf-8", "replace"), version)
            values = release.build_values(data, publishing=version)
        rows = rows_of(run, store, steps, values)
        if not whole:
            rows = {s.name: rows[s.name] for s in steps if s.name in rows}
        over = next((n for n, r in rows.items() if r["accepted"] and r["accepted"]["by"] == release.BY_DATA and any(x not in here for x in then if x["check"] == n)), None)
        if over:
            return f"{over} was accepted there by an [[accept]] that this checkout's data file has no more", None
        outside = next((n for n, r in rows.items() if r["image"] and r["image"].startswith("unsealed:")), None)
        if outside:
            return f"{outside} was built outside the build image", None
        for s in steps:   # the file by name, where the store still knows what the step read
            had = s.name in rows and material(store, rows[s.name]["key"])
            for k, paths in s.inputs if had else ():
                then, there = {x: (m, h) for x, m, h in had["inputs"].get(k, [])}, {x: (folder.files[x][0], folder.sums[x]) for x in paths}
                other = next((x for x in sorted({*then, *there}) if then.get(x) != there.get(x)), None)
                if other:
                    return f"{s.name} saw {'another' if other in then and other in there else 'no' if other in there else 'also a'} {other}", None
            given = {n: (rows[s.name]["env"] or {}).get(n) for n in s.env} if s.name in rows and values else {}
            other = next((n for n, v in given.items() if values.get(n) is not None and v != values[n]), None)
            if other:
                return f"{s.name} ran with another {other} than {release.data_path(release.newest(tree.files))} says", None
        bad, untold = again(steps, tree, {"release": folder}, rows, "the run")
        if bad or untold:
            return bad[0] + (f" (and {len(bad) - 1} more)" if bad[1:] else "") if bad else f"nobody knows the environment of {untold[0]} any more", None
        return "", {"run": run.name, "target": p["target"] if whole else target, "commit": p["commit"], "steps": [public(r) for r in rows.values()]}

    def newest(target):
        """(its newest whole green run or None, what the others lack)"""
        now, near = {s.name for s in l.graph.wanted(target)}, []
        for run, brought in runs_in(places):
            try:
                p = run.plan()
                if not now & {s["step"] for s in p["steps"]}:
                    continue
                why, found = lacks(run, brought, p, target, now)
            except PipeError as e:
                why, found = str(e).splitlines()[0], None
            if found:
                return found, near
            near.append(f"{run.name}: {why}")
        return None, near

    out, open_ = {}, []
    for target in WHOLE:
        found, near = newest(target)
        if found:
            out.setdefault((found["run"], found["target"]), found)
        else:
            open_.append(f"no whole green run of {target} is known for exactly these files, so this folder is not released" +
                         ("".join(f"\n  {x}" for x in near[:4]) if near else ": no run of it is known at all") +
                         f"\ncheck it: pipe run {target} --input release=DIR")
    if open_:
        raise PipeError("\n".join(open_), "FAIL")
    return list(out.values())


def touched(repo, commit, base):
    """The checks that `pipe check --base` would run at that commit."""
    with tempfile.TemporaryDirectory(prefix="pipe-touched-") as scratch:
        tree = keys.Tree.at(repo, commit, scratch)
        return set(catalogue.asked(graphs.load(tree, {}), tree, [], base=[base]).names)


def before_freeze(l, built, version, places):
    """The newest whole green runs of the two checks that a release asks for before its commit is frozen: `pipe check --full`, and `pipe check --base` the
    release before, which brings what is too long for every full check and was touched since then. Mostly nothing is, and the full run counts for both. -> (their rows for the receipt, {command nobody knows a green run of:
    what the newest runs of it lack}). They run on other machines: their runs are in the folders that the private file names."""
    def git(*args):
        return subprocess.run(["git", "-C", l.tree.repo, *args], capture_output=True, text=True, env=l.tree.env)

    def within(old, new):
        return git("merge-base", "--is-ancestor", old, new).returncode == 0

    tags = {t[1:]: t for t in git("tag", "--list", "v*").stdout.split() if release.is_version(t[1:]) and "-beta." not in t}
    last = max((v for v in tags if release.order(v) < release.order(version)), default=None, key=release.order)
    asked = {"check:full": "pipe check --full"}
    if last:
        asked["check:changed"] = f"pipe check --base {tags[last]}"

    def data(commit):
        """The [[accept]] tables that a commit has for this release."""
        r = git("show", f"{commit}:{release.data_path(version)}")
        return release.parse_data(r.stdout, version)["accept"] if r.returncode == 0 else []

    def lacks(run, brought, p, state, red):
        answer = state["answer"]
        by_key = answer == "FAIL" and any(x["by"] == BY_KEY for x in red)     # the data file speaks of this very run: then it has to speak of all that is red in it
        if p["dirty"]:
            return "it looked at a checkout with changes that are in no commit"
        if answer not in ("PASS", "ACCEPTED") and not by_key:
            return f"its answer is {answer}"
        if not (within(built, p["commit"]) and within(p["commit"], l.tree.commit)):
            return f"its commit {p['commit'][:12]} is not one between the build ({built[:12]}) and this checkout"
        if p["target"] == "check:changed" and not (p.get("base") and all(within(b, tags[last]) for b in p["base"])):
            return f"it compared with something younger than {tags[last]}"
        why = refused(p, brought, (0, formats.EXIT["FAIL"]) if by_key else (0,))
        if why:
            return why
        if not p.get("door") and p.get("trust") != "release":
            return "it was no run for a release, so it may have used what any run on this machine left in its store (PIPE_TRUST=release, as the door sets it)"
        for s in state["steps"]:
            if s.get("kind") == "check" and s.get("from"):
                return f"{s['step']} was taken from the store. Run this check with --again-checks"
        never = [s["step"] for s in state["steps"] if s["state"] != "ended"] if by_key else []
        if never:
            return f"{never[0]}{f' and {len(never) - 1} more' if never[1:] else ''} never ran in it"
        for x in red:
            if not x["reason"]:
                return f"{x['step']} was {x['verdict']}, and nothing says who accepted that"
            if x["by"] == release.BY_DATA and any(a["check"] == x["step"] and a not in data(l.tree.commit) for a in data(p["commit"])):
                return f"{x['step']} was accepted there by an [[accept]] that this checkout's data file has no more"
        return ""

    mine = {(a["check"], a["key"]): a["reason"] for a in data(l.tree.commit) if "key" in a}
    out, near, had = {}, {}, {}
    for run, brought in runs_in(places):
        with contextlib.suppress(PipeError):
            p = run.plan()
            what = p["target"]
            if what not in asked or what in out:
                continue
            state = report.state(run)
            red = excused(run, state["steps"], mine)
            why = lacks(run, brought, p, state, red)
            if why:
                near.setdefault(what, []).append(f"{run.name}: {why}")
            else:
                out[what] = {"run": run.name, "asked": asked[what], "commit": p["commit"], "base": p.get("base", []), "steps": len(p["steps"]),
                             "excused": [{k: x[k] for k in ("step", "verdict", "reason")} for x in red]}
                had[what] = {s["step"] for s in p["steps"]}
    if last and "check:full" in out and "check:changed" not in out:
        full = out["check:full"]
        try:
            lacks_ = sorted(touched(l.tree.repo, full["commit"], tags[last]) - had["check:full"])
            why = f"it has no {lacks_[0]}{f' and {len(lacks_) - 1} more' if lacks_[1:] else ''}, touched since {tags[last]}" if lacks_ else ""
        except PipeError as e:
            why = str(e).splitlines()[0]
        if why:
            near.setdefault("check:changed", []).insert(0, f"{full['run']}: {why}")
        else:
            out["check:changed"] = {**full, "asked": asked["check:changed"], "base": [git("rev-parse", f"{tags[last]}^{{commit}}").stdout.strip()]}
    return list(out.values()), {command: near.get(what, []) for what, command in asked.items() if what not in out}
