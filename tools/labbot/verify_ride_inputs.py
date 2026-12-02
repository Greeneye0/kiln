#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""T1 and L15 on a disposable dedicated lab with labbot-test installed."""
import argparse
import json
import math
import time

from labbot import Lab, LabBotError


def report(name, **fields):
    print(json.dumps(dict(check=name, **fields), sort_keys=True), flush=True)


def wait_for(sample, predicate, description, *, seconds=12):
    end = time.monotonic() + seconds
    while True:
        value = sample()
        if predicate(value):
            return value
        if time.monotonic() >= end:
            raise AssertionError(f"{description}: {value}")
        time.sleep(0.08)


def near(pos, x=0, y=0, z=0):
    return pos[0] + x, pos[1] + y, pos[2] + z


def horizontal(a, b):
    return math.dist((a[0], a[2]), (b[0], b[2]))


def check_input(a, b):
    neutral = a.drive()["command"]
    a.look(yaw=90, pitch=0)
    b.look(yaw=90, pitch=0)
    other = b.drive()["command"]
    start = wait_for(a.motion, lambda m: m.get("command") == neutral and "consumerStep" in m, "neutral input")
    b_start = wait_for(b.motion, lambda m: m.get("command") == other and "consumerStep" in m, "other neutral input")
    command = a.drive(y=1, sprint=True)["command"]
    driven = wait_for(a.motion, lambda m: m.get("command") == command and m.get("consumedY", 0) > 0.9 and
                      m.get("consumerStep", 0) >= m["commandStep"] and horizontal(start["position"], m["position"]) > 0.25,
                      "normal movement after synthetic stick input")
    other_during_drive = b.motion()
    assert other_during_drive["command"] == other and abs(other_during_drive["consumedY"]) < 0.001, other_during_drive
    assert horizontal(b_start["position"], other_during_drive["position"]) < 0.2, other_during_drive
    assert driven["source"] == "synthetic" and driven["hp"] > 0 and driven["hp"] == start["hp"], driven
    report("drive", before=start, active=driven, other=other_during_drive)

    release = a.drive()["command"]
    released = wait_for(a.motion, lambda m: m.get("command") == release and abs(m.get("consumedY", 1)) < 0.001 and
                        m.get("consumerStep", 0) >= m["commandStep"], "released movement")
    time.sleep(0.6)
    settled = a.motion()
    time.sleep(0.6)
    stopped = a.motion()
    assert horizontal(settled["position"], stopped["position"]) < 0.12, (settled, stopped)
    report("release", released=released, stopped=stopped)

    jump = a.drive(jump=True)["command"]
    up = wait_for(a.motion, lambda m: m.get("command") == jump and m["position"][1] > stopped["position"][1] + 0.15,
                  "in-game jump after held input", seconds=6)
    a.drive()
    report("jump", before=stopped, raised=up)


def check_offer(lab, a, b, *, baseline):
    at = a.position()
    target = lab.spawn_entity("Enemy_Scavenger_ColdHeights_SnowSabertooth_Tamed", *near(at, x=2, y=0.6))
    try:
        state = lambda: lab.call("offer_state", target=target)
        assert lab.call("offer_fixture", target=target, range=10)["added"]
        initial = wait_for(state, lambda s: s.get("offered") and s.get("owner") == "labbot-test", "live stock verb")
        assert initial["status"] == "Active" and initial["accepts"] == 0, initial
        moved = lab.call("move_fixture", target=target, steps=18, timeout=15)
        assert moved["meters"] > 0.5, moved
        moved_state = wait_for(state, lambda s: s.get("offered"), "offer after stock locomotion")
        report("moving stock offer", initial=initial, motion=moved, offered=moved_state)

        a.move_to(*near(moved_state["position"], z=2))
        b.move_to(*near(moved_state["position"], z=30))
        close = wait_for(state, lambda s: s.get("offered"), "offer kept active by near bot")
        far_request = b.accept(target)
        far = wait_for(state, lambda s: any(r["guest"] == far_request["guest"] for r in s["results"]), "far attempt result")
        report("far acceptance with another bot near", attempt=far_request, result=far)
        if not baseline:
            assert far["accepts"] == 0 and not far["results"][-1]["accepted"], far
        elif far["accepts"]:
            report("baseline accepted out of range", offer=close["offer"])

        offered = wait_for(state, lambda s: s.get("offered"), "offer available for stale request")
        wrong = offered["offer"] ^ (1 << 30)
        a.accept(target, offer=wrong)
        stale = wait_for(state, lambda s: any(r["offer"] == wrong for r in s["results"]), "stale offer attempt")
        assert stale["accepts"] == far["accepts"] and not stale["results"][-1]["accepted"], stale
        report("stale offer refused", result=stale)

        wait_for(state, lambda s: s.get("offered"), "offer available for valid request")
        a.accept(target)
        accepted = wait_for(state, lambda s: s.get("accepts", 0) == far["accepts"] + 1, "near player invokes offer handler")
        assert accepted["results"][-1]["accepted"], accepted
        report("near acceptance", result=accepted)

        assert lab.call("offer_fixture", target=target, remove=True)["removed"]
        removed = wait_for(state, lambda s: s["status"] == "None" and "offer" not in s, "offer and runtime removed")
        a.accept(target, offer=accepted["offer"])
        invalid = wait_for(state, lambda s: s["results"] != removed["results"], "removed offer request result")
        assert not invalid["results"][-1]["accepted"] and "accepts" not in invalid, invalid
        report("removed offer refused", result=invalid)
    finally:
        lab.destroy(target)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("port", type=int)
    parser.add_argument("--baseline", action="store_true", help="run only offer checks and record baseline far acceptance")
    args = parser.parse_args()
    with Lab(args.port, name="ride-evidence") as lab:
        a = lab.spawn("Ride Alder", group="least")
        a.ready()
        b = lab.spawn("Ride Birch", group="least")
        b.ready()
        try:
            report("bots joined", a=a.info(), b=b.info())
            # The game's first-time character spawn intro is 17.7 seconds.
            time.sleep(21)
            if not args.baseline:
                check_input(a, b)
            check_offer(lab, a, b, baseline=args.baseline)
        finally:
            a.leave()
            b.leave(drop=True)


if __name__ == "__main__":
    try:
        main()
    except (AssertionError, LabBotError) as exc:
        raise SystemExit(str(exc)) from exc
