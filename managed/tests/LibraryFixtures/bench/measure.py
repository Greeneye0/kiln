#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Collect, verify and compare adjacent trials on one runner. Uses only the standard library."""
from collections import Counter, defaultdict
import csv
import math
import os
from pathlib import Path
import platform
import random
import statistics
import subprocess
import sys
import time

FIELDS = "case sites threads links owners worker iterations ns locks bytes rss slots providers consumers".split()
ARMS = ("baseline", "candidate", "dynamic")
SEED = 334
RESAMPLES = 2_000


def quantile(ordered, fraction):
    index = fraction * (len(ordered) - 1)
    lo = int(index)
    return ordered[lo] + (ordered[min(lo + 1, len(ordered) - 1)] - ordered[lo]) * (index - lo)


def quantiles(values):
    ordered = sorted(values)
    return (quantile(ordered, .5), quantile(ordered, .95))


def compare(left, right):
    if len(left) != len(right) or len(left) < 10 or any(x <= 0 or not math.isfinite(x) for x in left + right):
        raise ValueError("missing or invalid matched observations")
    base, candidate = quantiles(left), quantiles(right)
    ratio = [(y / x - 1) * 100 for x, y in zip(left, right)]
    med, tail = quantiles(ratio)
    estimates = ([], [])
    # Resample the same indices for both arms and both statistics.
    rand = random.Random(SEED)
    for _ in range(RESAMPLES):
        indices = rand.choices(range(len(left)), k=len(left))
        a, b = quantiles(left[i] for i in indices), quantiles(right[i] for i in indices)
        for j in (0, 1):
            estimates[j].append((b[j] / a[j] - 1) * 100)
    for j in (0, 1):
        ordered = sorted(estimates[j])
        low, high = quantile(ordered, .025), quantile(ordered, .975)
        verdict = "regression" if low > 5 else "unresolved" if high >= 5 else "within"
        yield ("median" if j == 0 else "p95", base[j], candidate[j], (candidate[j] / base[j] - 1) * 100,
               low, high, med, tail, verdict)


def controls():
    for cost, expected in (([90] * 24, "within"), ([110] * 24, "regression"), ([90, 120] * 12, "unresolved")):
        if next(compare([100] * 24, cost))[-1] != expected:
            raise RuntimeError("ratio control failed")
    median, p95 = quantiles([2, 4, 3, 1])
    if median != 2.5 or not math.isclose(p95, 3.85):
        raise RuntimeError("quantile control failed")
    try:
        list(compare([1] * 24, [1] * 23))
    except ValueError:
        return
    raise RuntimeError("incomplete sample accepted")


def verify_rows(path):
    groups = defaultdict(dict)
    with path.open() as source:
        for fields in csv.reader(source, delimiter="\t"):
            if len(fields) != len(FIELDS):
                raise ValueError(f"bad measurement record {fields}")
            case, sites, threads, links, owners, worker, iterations, ns, *_ = fields
            key = (case, sites, threads, links, owners)
            if (int(worker) in groups[key] or int(iterations) < 1 or
                    not math.isfinite(float(ns)) or float(ns) <= 0):
                raise ValueError(f"bad worker record {fields}")
            groups[key][int(worker)] = fields
    if not groups:
        raise ValueError("workload returned no data")
    for key, workers in groups.items():
        if set(workers) != set(range(int(key[2]))) or len({row[6] for row in workers.values()}) != 1:
            raise ValueError(f"unequal worker samples in {key}")
        yield key, list(workers.values())


def report(out, series, count):
    flags = Counter()
    with (out / f"costs-{count}.tsv").open("w") as costs, (out / f"comparisons-{count}.tsv").open("w") as pairs:
        rows = csv.writer(costs, delimiter="\t", lineterminator="\n")
        tests = csv.writer(pairs, delimiter="\t", lineterminator="\n")
        rows.writerow(FIELDS[:5] + ["arm", "pairs", "median_ns", "p95_ns", "variance_ns2"])
        tests.writerow(FIELDS[:5] + ["reference", "arm", "pairs", "stat", "reference_ns", "arm_ns",
                                      "slowdown_pct", "lo95_pct", "hi95_pct", "paired_median_pct",
                                      "paired_p95_pct", "verdict"])
        for key, group in sorted(series.items()):
            for arm, samples in group.items():
                if len(samples) != count:
                    raise ValueError(f"missing pair in {key} {arm}")
                rows.writerow([*key, arm, count, *quantiles(samples), statistics.variance(samples)])
            if "baseline" in group and "candidate" not in group:
                raise ValueError(f"missing candidate control {key}")
            for left, right in zip(ARMS, ARMS[1:]):
                if left in group and right in group:
                    for result in compare(group[left], group[right]):
                        tests.writerow([*key, left, right, count, *result])
                        flags[(right, result[-1])] += 1
    if not all(any(key[0] == arm for key in flags) for arm in ARMS[1:]):
        raise ValueError("a comparison arm is missing")
    print(f"{count} pairs, {len(series)} cases. Comparisons by arm and statistic {dict(flags)}", flush=True)
    return any(key[1] == "unresolved" for key in flags)


def check_matrix(mode, schema):
    if mode == "native":
        coverage = {("observe", links, owners) for links, owners in
                    ((0, 0), (1, 1), (8, 1), (8, 2), (8, 4), (8, 8), (32, 1))}
        for arm in ARMS:
            rows = {row[:5] for row in schema[arm]}
            required = coverage.copy()
            if arm != "dynamic":
                required.update((("before", 0, 0), ("before", 1, 1)))
            for case, links, owners in required:
                for sites in ("shared", "distinct"):
                    for threads in (1, 2, 4, 8, 16):
                        if (case, sites, str(threads), str(links), str(owners)) not in rows:
                            raise ValueError(f"incomplete native matrix {arm}, {case}")
    elif mode == "callers":
        required = {("caller", "tick", "1", "0", str(n), "64000") for n in (1, 8, 64, 256)}
        for arm in ARMS:
            if required != schema[arm]:
                raise ValueError(f"incomplete caller matrix {arm}")
    elif mode == "actions":
        names = {"bound-call": 0, "call-before": 1, "call-after": 1, "call-pair": 2,
                 "call-edit": 1, "call-cancel": 1, "call-original": 1, "tap-observe": 1, "tap-edit": 1}
        required = {(name, "tick", "1", str(count), "2" if count else "1", "64000")
                    for name, count in names.items()}
        for arm in ARMS:
            if not required.issubset(schema[arm]):
                raise ValueError(f"missing tick controls {arm}, {required - schema[arm]}")
    elif mode == "managed":
        for arm in ARMS:
            rows = {row[:5] for row in schema[arm]}
            for count in (0, 1, 8, 32):
                if ("modifier", "tick", "1", str(count), str(1 + count)) not in rows:
                    raise ValueError(f"missing modifier {arm}, {count}")
            if arm == "dynamic":
                for count in (1, 10, 100):
                    for case in ("provider-start", "provider-stop"):
                        if (case, "tick", "1", "0", str(count)) not in rows:
                            raise ValueError(f"missing provider cost {arm}, {count}")
                names = {"cold-bind", "bound-quote", "attribution-flow", "incomplete-rollback", "compatible-reload"}
            else:
                names = {"empty-start", "empty-stop", "empty-tick"}
            if not names.issubset(row[0] for row in rows):
                raise ValueError(f"incomplete managed measurements {arm}")
    control = {row[:5]: row[5] for row in schema["candidate"]}
    for arm in ("baseline", "dynamic"):
        for row in schema[arm]:
            if arm == "baseline" and row[:5] not in control:
                raise ValueError(f"missing candidate case {row}")
            if row[:5] in control and control[row[:5]] != row[5]:
                raise ValueError(f"{arm} iteration mismatch")


def invoke(mode, command, arm, rows, trial):
    # Each provider count pays its own first-use and JIT costs.
    counts = (1, 10, 100) if mode == "managed" and arm == "dynamic" else (1,)
    for count in counts:
        path = rows if count == 1 else rows.with_suffix(".extra")
        subprocess.run(command, env=dict(os.environ, KILN_MEASURE_ARM=arm, KILN_MEASURE_COUNT=str(count),
                       KILN_MEASURE_OUT=str(path), KILN_MEASURE_PAIR=str(trial)), check=True)
        if path != rows:
            with rows.open("ab") as combined:
                combined.write(path.read_bytes())
            path.unlink()


def collect(mode, out, commands, smoke, precision=False):
    if smoke:
        for arm in ARMS:
            invoke(mode, commands[arm], arm, out / f"{arm}.tsv", 0)
        schema = {arm: {(*key, workers[0][6]) for key, workers in verify_rows(out / f"{arm}.tsv")} for arm in ARMS}
        check_matrix(mode, schema)
        print("Smoke cases", {arm: len(schema[arm]) for arm in ARMS})
        return
    series = defaultdict(lambda: defaultdict(list))
    schema = {}
    with (out / "measurements.tsv").open("x") as raw:
        writer = csv.writer(raw, delimiter="\t", lineterminator="\n")
        writer.writerow(["pair", "position", "arm", "start_utc", *FIELDS])
        # Independent follow-up to the standard study. Select the fixed
        # sample count before collection and retain every paired trial.
        checkpoints = (480,) if precision else (24, 72)
        for trial in range(1, checkpoints[-1] + 1):
            for position, arm in enumerate(ARMS if trial % 2 else reversed(ARMS)):
                rows = out / "trial.tmp"
                start = time.time_ns()
                invoke(mode, commands[arm], arm, rows, trial)
                seen = set()
                for key, workers in verify_rows(rows):
                    seen.add((*key, workers[0][6]))
                    series[key][arm].append(statistics.mean(float(w[7]) for w in workers))
                    writer.writerows([trial, position, arm, start, *w] for w in workers)
                if schema.setdefault(arm, seen) != seen:
                    raise ValueError(f"{arm} workload changed")
                rows.unlink()
                raw.flush()
            if trial == 1:
                check_matrix(mode, schema)
            if trial % 6 == 0:
                print(f"Completed pair {trial}", flush=True)
            if trial in checkpoints and not report(out, series, trial):
                break


if __name__ == "__main__":
    controls()
    if len(sys.argv) == 2 and sys.argv[1] == "--self-test":
        print("Paired threshold, interpolation and incomplete-trial controls passed")
    else:
        mode, directory, baseline, candidate, *args = sys.argv[1:]
        if args not in ([], ["--smoke"], ["--precision"]):
            raise ValueError(args)
        root = Path(directory).resolve()
        with (root / "machine.txt").open("a") as info:
            print(platform.platform(), sys.version, file=info)
            print("Allowed CPUs", sorted(os.sched_getaffinity(0)), file=info)
        if mode in ("native", "actions", "callers"):
            commands = {arm: [baseline if arm == "baseline" else candidate, "--measure"] for arm in ARMS}
        elif mode == "managed":
            commands = {arm: ["dotnet", baseline if arm == "baseline" else candidate,
                              "-class", "Kiln.Host.Tests.LibraryMeasurements", "-silent"] for arm in ARMS}
        else:
            raise ValueError(mode)
        collect(mode, root, commands, args == ["--smoke"], args == ["--precision"])
