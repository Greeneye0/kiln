#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Read the same disposable lab twice. Never create, start, stop or change a server.

Before each approved labstart, touch OUT/boot1.request or OUT/boot2.request respectively.
After the first start, run --phase 1 --lab-dir LAB --out OUT. This records a checkpoint.
Cleanly stop only that lab, recording the stop output in OUT/stop1.log. Copy its kiln.log
to OUT/boot1.log and kiln/state/exit-code.txt to OUT/stop1.txt before
requesting the second start. After restart use --phase 2 with the same directories.
Only a successful phase 2 is a verdict. See docs/kiln/services/routines.md.
"""
import argparse
import json
import math
import os
from pathlib import Path
import re
import time

MOD = "routines-travel-test"
CHECKS = {
    1: ("capabilities bot base actors assigned walk moved follow manual yield resume return unsupported-setup unsupported floor "
        "teleport-start teleport-outside teleport-landed teleport-refused teleport-retry walk-back "
        "left rejoined gone workers-assigned workers-complete simultaneous effects-once released "
        "pending-assigned pending-started rollback debit pending-saved").split(),
    2: "capabilities restored replay receipt replay-once cleanup".split(),
}
GUID = r"([a-f0-9]{32})"
TICKS_AT_EPOCH = 621355968000000000


def lines(log):
    result = []
    for raw in log.splitlines(keepends=True):
        if not raw.endswith("\n"):
            continue  # log writer has not finished the line
        body = raw.partition(MOD + ": ")[2].strip()
        if body.startswith(("RUN", "PASS", "FAIL")):
            result.append(body)
    return result


def require(ok, why):
    if not ok:
        raise ValueError(why)


def walk(row, worker):
    point = r"\(([^()]+)\)"
    match = re.fullmatch(rf"PASS [\w-]+ npc={worker} task=([1-9]\d*) before={point} after={point} target={point} counters=(\d+),(\d+)", row)
    require(match and match[5] == match[6] and int(match[5]) <= 255, "wrong walker or teleport counter")
    before, after, target = [tuple(map(float, match[i].split(","))) for i in (2, 3, 4)]
    require(all(len(p) == 3 and all(map(math.isfinite, p)) for p in (before, after, target)), "invalid walk positions")

    def within(p):
        return math.hypot(p[0] - target[0], p[2] - target[2]) <= 4 and abs(p[1] - target[1]) <= 2

    require(not within(before) and within(after) and math.dist(after, target) < math.dist(before, target), "unproven arrival")
    return int(match[1]), target


def validate(rows, phase, requested, first=None):
    """One ordered, complete run of this scenario. No partial or skipped controls."""
    require(len(rows) == len(CHECKS[phase]) + 2, f"run {phase} missing, extra or repeated evidence")
    begin = re.fullmatch(rf"RUN{phase} BEGIN scenario={GUID} boot=([1-9]\d*) pid=([1-9]\d*)", rows[0])
    end = re.fullmatch(rf"RUN{phase} DONE pass=(\d+) fail=0 job={GUID} worker=([1-9]\d*)", rows[-1])
    require(begin and end, f"invalid run {phase} boundaries or failures reported")
    scenario, boot, _ = begin.groups()
    count, job, worker = end.groups()
    require(int(scenario, 16) and int(job, 16) and int(count) == len(CHECKS[phase]), "invalid ids or pass count")
    require(int(boot) > requested, "stale server boot")
    checks = {}
    for row, name in zip(rows[1:-1], CHECKS[phase]):
        require(row == "PASS " + name or row.startswith("PASS " + name + " "), f"missing PASS {name}")
        checks[name] = row
    if phase == 1:
        actors = re.fullmatch(r"PASS actors first=([1-9]\d*) second=([1-9]\d*)", checks["actors"])
        require(actors and actors[1] == worker and actors[2] != worker, "worker identity mismatch")
        walks = [walk(checks[k], worker) for k in ("walk", "follow", "return", "walk-back")]
        require(math.dist(walks[0][1], walks[1][1]) > 8, "follow target did not move")
        landed = re.fullmatch(rf"PASS teleport-landed npc={worker} task=([1-9]\d*) counters=(\d+),(\d+)", checks["teleport-landed"])
        retry = re.fullmatch(r"PASS teleport-retry task=([1-9]\d*)", checks["teleport-retry"])
        require(landed and retry and int(landed[2]) != int(landed[3]) and max(map(int, landed.groups()[1:])) <= 255
                and checks["teleport-refused"] == f"PASS teleport-refused task={landed[1]}", "unproven teleport refusal")
        tasks = [w[0] for w in walks[:3]] + [int(landed[1]), int(retry[1]), walks[3][0]]
        require(tasks == sorted(set(tasks)), "reused or out-of-order task")
        effects = re.fullmatch(r"PASS workers-complete effects=(\d+)", checks["workers-complete"])
        seats = re.fullmatch(rf"PASS simultaneous first={worker} spot=([01]) second={actors[2]} spot=([01])", checks["simultaneous"])
        per_worker = re.fullmatch(r"PASS effects-once first=(\d+) second=(\d+)", checks["effects-once"])
        require(seats and seats[1] != seats[2], "workers did not occupy different spots")
        require(effects and per_worker and min(map(int, per_worker.groups())) >= 2 and
                sum(map(int, per_worker.groups())) == int(effects[1]), "inconsistent completed worker effects")
        refund = re.fullmatch(rf"PASS rollback job={GUID} owner={MOD} before=5 paid=4 refunded=5", checks["rollback"])
        require(refund and int(refund[1], 16) and refund[1] != job, "missing or reused compensated job")
        payment, counts = "debit", "before=5 after=4"
        snapshot = re.fullmatch(rf"PASS pending-saved worker={worker} job={job} world={GUID} generation=([1-9]\d*)", checks["pending-saved"])
    else:
        require(first and first[:3] == (scenario, job, worker), "different scenario, job or worker")
        require(int(boot) > first[3], "same process or earlier boot")
        payment, counts = "receipt", "before=3 after=3"
        snapshot = re.fullmatch(rf"PASS restored worker={worker} job={job} world={GUID} generation=([1-9]\d*) match=(?:Exact|Staged)", checks["restored"])
        require(checks["replay"] == f"PASS replay worker={worker} job={job} invocation=0" and
                checks["replay-once"] == "PASS replay-once replays=1 new=0 mutations=1", "unproven replay")
    require(snapshot and int(snapshot[1], 16), "saved identity mismatch")
    receipt = re.fullmatch(rf"PASS {payment} job={job} owner={MOD} ticket=([1-9]\d*) step=([1-9]\d*) {counts}", checks[payment])
    require(receipt, "incorrect debit, receipt owner or slot count")
    if phase == 2:
        require(receipt.groups() == first[4:6], "different receipt after restart")
        require(snapshot[1] == first[6] and int(snapshot[2]) >= first[7], "different world or older generation")
    return scenario, job, worker, int(boot), *receipt.groups(), snapshot[1], int(snapshot[2])


def requested(out, phase):
    return TICKS_AT_EPOCH + (out / f"boot{phase}.request").stat().st_mtime_ns // 100


def run(lab, out, phase, seconds):
    lab = lab.resolve(strict=True)
    checkpoint = out / "run1.json"
    report = out / f"phase{phase}.txt"
    previous, rows = [], []
    try:
        first = None
        start = requested(out, phase)
        if phase == 1:
            require(not checkpoint.exists(), "choose a fresh output directory")
        else:
            saved = json.loads(checkpoint.read_text())
            require(saved["lab"] == str(lab), "different lab directory")
            previous = saved["lines"]
            first = validate(previous, 1, requested(out, 1))
            closed = lines((out / "boot1.log").read_text(encoding="utf-8", errors="replace"))
            require(closed == previous, "first log changed after checkpoint")
            stopping = (out / "stop1.log").read_text(encoding="utf-8", errors="replace")
            require(any(row.endswith(f"lab {lab.name} stopped") for row in stopping.splitlines()) and
                    "kill -9" not in stopping and "not running" not in stopping, "missing normal shutdown of this lab")
            stop = out / "stop1.txt"
            when = TICKS_AT_EPOCH + stop.stat().st_mtime_ns // 100
            saved_at = TICKS_AT_EPOCH + checkpoint.stat().st_mtime_ns // 100
            require(stop.read_text().strip() == "0" and first[3] < saved_at <= when <= start, "missing clean stop between boots")
        log = lab / "kiln/logs/kiln.log"
        end = time.monotonic() + seconds
        while True:
            try:
                rows = lines(log.read_text(encoding="utf-8", errors="replace"))
            except FileNotFoundError:
                rows = []
            if previous and rows[:len(previous)] == previous:
                rows = rows[len(previous):]  # append-only log, or a fresh log on this boot
            if any(row.startswith(("FAIL", f"RUN{phase} DONE", "RUN0 DONE")) for row in rows):
                break
            require(time.monotonic() < end, f"run {phase} timed out")
            time.sleep(3)
        validate(rows, phase, start, first)
        if phase == 1:
            with checkpoint.open("x") as f:
                json.dump({"lab": str(lab), "lines": rows}, f)
            verdict = "CHECKPOINT only. Clean stop and second boot required."
        else:
            verdict = "PASS both boots"
        rc = 0
    except (ValueError, OSError, KeyError, TypeError) as exc:
        verdict, rc = f"FAIL phase {phase} {exc}", 1
    report.write_text("\n".join(rows + [verdict]) + "\n")
    (out / "summary.txt").write_text("\n".join(previous + rows + [verdict]) + "\n")
    print(verdict, flush=True)
    return rc


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--phase", required=True, type=int, choices=(1, 2))
    for flag, env in (("--lab-dir", "KILN_LAB_DIR"), ("--out", "KILN_LAB_OUT")):
        parser.add_argument(flag, type=Path, default=os.getenv(env), required=not os.getenv(env))
    args = parser.parse_args()
    raise SystemExit(run(args.lab_dir, args.out, args.phase, 2400 if args.phase == 1 else 900))
