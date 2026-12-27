# SPDX-License-Identifier: MIT
"""What a target would do, and why: each step's key, whether its result is stored, how long it takes. Builds and changes nothing."""
import dataclasses
import heapq
import json
import os
import statistics

import graph as graphs
import keys
import shards
from execute import OVERSELL, PATIENCE_S, doubt, fits, no_private, share
from formats import EXIT, PipeError, outputs_digest
from shared import shareable


@dataclasses.dataclass
class Row:
    step: graphs.Step
    key: str | None          # None: known when its dependencies are made
    action: str              # run | take
    because: str
    est_s: float
    measured: bool           # est_s comes from real results
    seen: tuple | None = None   # (peak MB, cores busy) of its last passes (sizes)


@dataclasses.dataclass
class Plan:
    target: str
    rows: list
    missing: list            # [(exit code, text)]
    unnamed: list
    unnamed_rule: str
    seconds: float


def estimate(store, step, cls, times=None):
    """Median of the last five passes on this class of machine, else on any, else what the door knows (times: {step: seconds}),
    else est_s."""
    for want in (cls, None):
        found = [r["wall_s"] for r in store.last(step.name, 5, verdict="PASS", cls=want) if r["reused_from"] is None]
        if found:
            return statistics.median(found), True
    if times and step.name in times:
        return times[step.name], True
    return step.est_s, False


def sizes(store, steps, cls, told=None):
    """{step: (peak MB, cores busy)}: the most of what its last passes took, on this class of machine, else on any, and of what the door
    knows (told: {step: [peak MB, cores busy]}). A step of which nothing is known is not in it: it gets all that it names (execute.share)."""
    out = {}
    for s in steps:
        found = []
        for want in (cls, None):
            found = [(r["peak_mb"], r["cpu_s"] / r["wall_s"]) for r in store.last(s.name, 5, verdict="PASS", cls=want)
                     if r["reused_from"] is None and r["peak_mb"] > 0 and r["wall_s"] > 0]   # 0 MB: nothing was measured
            if found:
                break
        said = (told or {}).get(s.name)
        if isinstance(said, list) and len(said) == 2 and all(type(x) in (int, float) and 0 <= x < 1e9 for x in said) and said[0]:
            found.append(tuple(said))
        if found:
            out[s.name] = max(x[0] for x in found), max(x[1] for x in found)
    return out


def choose(graph, target, only=()):
    """The steps of a target, or of the named ones among them."""
    steps = graph.wanted(target)
    if not only:
        return steps
    inside = {s.name for s in steps}
    names = {}
    for o in only:
        for s in graph.wanted(o):
            if s.name not in inside:
                raise PipeError(f"--only {o}: {s.name} is not part of {target}")
            names[s.name] = s
    return [s for s in steps if s.name in names]


def with_times(steps, store, cls):
    """The steps, each shard with the last known seconds of its project's units: on this class of machine, else on any."""
    known, out = {}, []
    for s in steps:
        whole = s.name.rpartition("@")[0]
        if s.shard in ("", "sum"):
            out.append(s)
            continue
        if whole not in known:
            last = store.last(whole, verdict="PASS", cls=cls) or store.last(whole, verdict="PASS")
            known[whole] = tuple(sorted(shards.units_of(last[0]).items())) if last else ()
        out.append(dataclasses.replace(s, times=known[whole]))
    return out


def ahead(steps):
    """What can be made before the release's commit exists: everything that is built and does not see version, commit or date,
    directly or through a dependency."""
    names, out = set(), []
    for s in steps:
        if s.reused and not s.stamp and not s.problem and not s.inputs and set(s.deps) <= names:
            names.add(s.name)
            out.append(s)
    return out


def hash_inputs(steps, folders, threads):
    """Reads the files of the input folders that these steps name."""
    wanted = {}
    for s in steps:
        for name, paths in s.inputs:
            wanted.setdefault(name, set()).update(paths)
    for name, paths in wanted.items():
        folders[name].hash(sorted(paths), threads)
    return {name: keys.key_of(json.dumps([[p, folders[name].files[p][0], folders[name].sums[p]] for p in sorted(paths)]).encode())
            for name, paths in wanted.items()}


def make(graph, target, steps, tree, folders, store, machine, fresh=False, *, anew=(), shared=None, times=None, later=(), seen=None,
         again_checks=False, doubted=frozenset()):
    """Call hash_inputs first. shared: the store behind the door (shared.Shared), whose door also brings the machine for effects. later: the
    steps that read what this very run makes; nothing is known of their files yet. again_checks, doubted: as in execute.Engine; a green
    check that only the shared store has is not looked for here, one by one that takes too long, and counts as to run."""
    nothing = {"digest": outputs_digest([]), "outputs": []}
    rows, made, missing = [], {}, []
    for s in steps:
        key, material, problem = None, None, "" if s.name in later else s.problem
        if s.name not in later and all(d in made for d in s.deps):
            try:
                material = keys.material(s, tree, folders, keys.digests_for(s, made), image=keys.image_of(s, machine.name))
                key = keys.key_of(material)
            except PipeError as e:
                problem = problem or str(e)
        old = store.result(s.name, key) if key else None
        again = fresh or s.name in anew
        check = keys.takeable(s) and not (again_checks or {s.name, s.name.partition("@")[0]} & doubted)
        there = False
        if shared and key and not again and not (old and store.usable(old)) and shareable(s, keys.image_of(s, machine.name)):
            far = shared.look(s.name, key)
            old, there = far or old, far is not None
        est, measured = estimate(store, s, machine.cls, times)
        if problem:
            missing.append((EXIT["BROKEN"], f"{s.name}: {problem}"))
        lacks = [n for n in s.needs if not machine.offers(n) and not (shared and n == "pc")]
        if (s.reused or check) and old and not again and (there or store.usable(old)) and not (check and doubt(s, old)):
            made[s.name] = old
            rows.append(Row(s, key, "take", f"stored: made on {old['machine']}, {old['began']}", 0.0, True))
            continue
        if lacks:
            missing.append((EXIT["INFRA"], f"{s.name}: this machine does not offer {', '.join(lacks)}; start it on one that does, or add --has"))
        missing += [(EXIT["INFRA"], f"{s.name}: {why}") for why in (tree.away(p) for p in s.src if tree.files[p][0] == keys.SUBMODULE) if why]
        lacks = [n for n in s.private if not os.environ.get(n)]
        if lacks:
            missing.append((EXIT["INFRA"], f"{s.name}: {no_private(lacks)}"))
        if s.name in later:
            because = "reads what this run makes"
        elif key is None:
            because = "after " + ", ".join(d for d in s.deps if d not in made)[:60] if not problem else "cannot run"
        elif again:
            because = "--fresh" if fresh else "--anew"
        elif s.reused:
            because = what_changed(store, s, material)
        elif check and old:
            because = f"runs again: {doubt(s, old)}"
        elif check:
            because = "not green yet with these inputs on this machine"
        elif old:
            because = f"always runs; {'passed' if old['verdict'] == 'PASS' else old['verdict']} for these inputs on {old['machine']}, {old['began']}"
        else:
            because = "always runs"
        rows.append(Row(s, key, "run", because, est, measured, (seen or {}).get(s.name)))
        if not s.out and s.kind in ("check", "lab"):  # nothing comes out of it, so what waits for it has a key all the same
            made[s.name] = nothing
    seconds, impossible = forecast(rows, machine)
    missing += [(EXIT["INFRA"], f"{s.name}: needs {s.ram_gb:g} GB of memory, this machine has {machine.ram_gb:g} for the engine") for s in impossible]
    if graph.unnamed and graph.unnamed_rule == "fail":
        shown = ", ".join(graph.unnamed[:5]) + (f" and {len(graph.unnamed) - 5} more" if graph.unnamed[5:] else "")
        missing.append((EXIT["BROKEN"], f"no step's src names {shown}: add it to the step that reads it, or to [unused] in {graphs.STEPS_FILE} with the reason"))
    return Plan(target, rows, missing, graph.unnamed, graph.unnamed_rule, seconds)


def what_changed(store, step, material):
    """Why a stored result does not fit: the first differences to the newest one."""
    last = store.last(step.name)
    if not last:
        return "never made here"
    before = store.read(last[0]["key"])
    if before is None:
        return "its last inputs are no longer known"
    if last[0]["key"] == keys.key_of(material):
        return "its last result was " + last[0]["verdict"] if last[0]["verdict"] != "PASS" else "an output of it is gone from the store or damaged"
    lines = keys.differences(json.loads(before), json.loads(material))
    return "; ".join(lines[:2]) + (f" and {len(lines) - 2} more" if lines[2:] else "")


def forecast(rows, machine, more=0):
    """(seconds, steps that never fit): the engine's own rule played through with the estimates. more: so many helpers like this
    machine. Effects that it does not offer run on a machine of their own."""
    ways, by_name = {}, {r.step.name: r for r in rows}
    for r in reversed(rows):
        ways[r.step.name] = ways.get(r.step.name, 0.0) + r.est_s
        for d in r.step.deps:
            ways[d] = max(ways.get(d, 0.0), ways[r.step.name])
    impossible = [r.step for r in rows if r.action == "run" and r.step.ram_gb > machine.ram_gb]
    left = {r.step.name: set(r.step.deps) for r in rows if r.step not in impossible}
    done = {r.step.name for r in rows if r.action == "take"} | {s.name for s in impossible}
    left = {n: d - done for n, d in left.items() if n not in done}
    # Each room holds free cores, free GB and by step how much further it can grow.
    rooms = [[int(machine.cores * OVERSELL), machine.ram_gb, {}] for _ in range(1 + more)]
    pc = [1 << 20, 1e9, {}]
    now, running, held = 0.0, [], {}
    while left or running:
        full = False   # one waits too long for room here: nothing smaller goes past it, only to helpers
        ready = sorted((n for n, d in left.items() if not d), key=lambda n: -ways[n])
        timing = [n for n in ready if by_name[n].step.cls == "timing"]  # each has a machine for itself, once nothing else can start there
        for n in [n for n in ready if n not in timing]:
            s = by_name[n].step
            for room in [pc] if "pc" in s.needs and not machine.offers("pc") else rooms[full:1] if s.inputs else rooms[full:]:
                got = share(s, s.ram_gb, by_name[n].seen, machine.cores, room[0])
                if got and fits(room[1], max(room[2].values(), default=0), s.ram_gb, got[2]):
                    _, cores, gb = got
                    room[0], room[1] = room[0] - cores, room[1] - gb
                    room[2][n] = s.ram_gb - gb
                    heapq.heappush(running, (now + by_name[n].est_s, n, cores, gb, id(room), room))
                    del left[n]
                    break
            else:
                full |= now - held.setdefault(n, now) > PATIENCE_S
        for n in timing:
            s = by_name[n].step
            room = next((r for r in rooms[:1 if s.inputs else None] if r[0] == int(machine.cores * OVERSELL)), None)
            if room:
                heapq.heappush(running, (now + by_name[n].est_s, n, room[0], 0.0, id(room), room))
                room[0] = 0
                del left[n]
        if not running:
            break
        now, n, grant, gb, _, room = heapq.heappop(running)
        room[0], room[1] = room[0] + grant, room[1] + gb
        room[2].pop(n, None)
        for d in left.values():
            d.discard(n)
    return now, impossible
