#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""split = "class" (or "file", "spec"): which shard runs which unit, and whether all shards together ran everything.

The engine starts ENTRY/NAME@1of4 … @4of4. Each one lists all units of its project, asks pick() for its own and says in its
report what there was and what it ran. ENTRY/NAME itself is no program: add_up() makes its result from theirs.

For a step's script:  shards.py 2of4 TIMES.json <units   prints this shard's units, one per line."""
import json
import re
import statistics
import sys

from formats import PipeError

SPLITS = ("class", "file", "spec")
SHARD = re.compile(r"([1-9][0-9]*)of([1-9][0-9]*)")
TIMES = ".times.json"   # below $PIPE_DEP: {unit: seconds} as last measured


def pick(units, shard, times):
    """The units of one shard, sorted. Every shard comes to the same split: the longest unit first, each to the shard with the least
    to do. A unit that was never measured counts like the middle one of the others."""
    m = SHARD.fullmatch(shard)
    if not m or int(m[1]) > int(m[2]):
        raise PipeError(f"{shard!r} is no shard: it looks like 2of4")
    known = [times[u] for u in units if u in times]
    middle = statistics.median(known) if known else 1.0
    cost = {u: max(times.get(u, middle), 0.001) for u in units}
    load, parts = [0.0] * int(m[2]), [[] for _ in range(int(m[2]))]
    for u in sorted(cost, key=lambda u: (-cost[u], u)):
        i = load.index(min(load))
        load[i] += cost[u]
        parts[i].append(u)
    return sorted(parts[int(m[1]) - 1])


def units_of(result):
    """{unit: seconds} of an added-up result."""
    return {u: s for u, (_, s) in ((result.get("tests") or {}).get("units") or {}).items()}


def known_times(times):
    """The times of a step as another machine tells them, checked, in the form that a Step has them."""
    if not isinstance(times, dict) or not all(type(s) in (int, float) and 0 <= s < 1e6 for s in times.values()):
        raise PipeError("the times that a shard is split by are no table of seconds")
    return tuple(sorted(times.items()))


def add_up(results):
    """The shards' results, which all passed -> (faults, tests). No fault: every unit ran in exactly one shard, with all its cases.

    A shard reports  tests = {"run": 9, "skipped": 0, "units": {unit: [cases it ran, seconds]}, "whole": {unit: cases there are}}."""
    faults, ran, where, whole, first = [], {}, {}, None, ""
    total = {"run": 0, "skipped": 0, "why": {}}
    for r in results:
        name, tests = r["step"], r["tests"] or {}
        if not isinstance(tests.get("units"), dict) or not isinstance(tests.get("whole"), dict):
            faults.append(f"{name} did not report its units and the whole (tests.units, tests.whole)")
            continue
        if whole is None:
            whole, first = tests["whole"], name
        elif tests["whole"] != whole:
            odd = min(u for u in {*whole, *tests["whole"]} if whole.get(u) != tests["whole"].get(u))
            faults.append(f"{odd}: {first} sees {whole.get(odd, 0)} test cases in it, {name} sees {tests['whole'].get(odd, 0)}")
        for u, (cases, seconds) in tests["units"].items():
            if u in where:
                faults.append(f"{u} ran in two shards: {where[u]} and {name}")
            where[u], ran[u] = name, [cases, seconds]
        total["run"] += tests.get("run", 0)
        total["skipped"] += tests.get("skipped", 0)
        for k, n in (tests.get("why") or {}).items():
            total["why"][k] = total["why"].get(k, 0) + n
    for u, cases in sorted((whole or {}).items()):
        if u not in ran:
            faults.append(f"{u} is in no shard: its {cases} test cases did not run")
        elif ran[u][0] != cases:
            faults.append(f"{u} has {cases} test cases, {where[u]} ran {ran[u][0]}")
    faults += [f"{u} ran in {where[u]}, but no shard names it in the whole" for u in sorted(ran) if u not in (whole or {})]
    if not whole and not faults:
        faults.append("no shard found any test")
    return faults, {**total, "units": ran}


def main():
    if len(sys.argv) != 3:
        raise PipeError("usage: shards.py 2of4 TIMES.json <units")
    with open(sys.argv[2], encoding="utf-8") as f:
        times = json.load(f)
    for u in pick(sys.stdin.read().splitlines(), sys.argv[1], times):
        print(u)


if __name__ == "__main__":
    try:
        main()
    except PipeError as e:
        sys.exit(f"shards.py: {e}")
