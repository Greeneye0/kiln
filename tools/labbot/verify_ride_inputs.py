#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""T1 and L15 on a disposable dedicated lab with labbot-test installed."""
import argparse
from concurrent.futures import ThreadPoolExecutor
import json
import math
import time

from labbot import Lab, LabBotError


def report(name, **fields):
    print(json.dumps(dict(check=name, **fields), sort_keys=True), flush=True)


def fixture_bot(lab, name, group="least"):
    bot = lab.join(name, group=group)
    try:
        bot.wait_ready()
        return bot
    except BaseException:
        # The caller has no handle to clean up until the join completes.
        try:
            bot.leave(drop=True, wait=False)
        except LabBotError:
            pass
        raise


def check_seat_sample(state, request, *, count=1, session=None, closed=False):
    """The lab returns attempts for the entire fixture, including other riders."""
    assert state.get("body") == request["target"], state
    attempts = state["attempts"]
    if len(attempts) < count and session is None:
        return state
    assert len(attempts) == count, state
    attempt = attempts[-1]
    assert attempt["rider"] == request["guest"], attempt
    if session is not None:
        assert attempt["id"] == session, attempt
    if closed:
        assert attempt["initial"] != "Active" and attempt["status"] != "Active", attempt
        if attempt["status"] in ("Ended", "Refused"):
            assert not state["attachmentInstalled"] and not state["slotInstalled"] and state["held"] == "None", state
    return state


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
    a.look(yaw=180, pitch=0)
    b.look(yaw=180, pitch=0)
    other = b.drive()["command"]
    def neutral_ready(m, command):
        return m.get("command") == command and "consumerStep" in m and m["ready"] and m["spawning"] is False

    start = wait_for(a.motion, lambda m: neutral_ready(m, neutral), "ready after the spawn intro with neutral input", seconds=60)
    b_start = wait_for(b.motion, lambda m: neutral_ready(m, other), "second bot ready with neutral input", seconds=60)
    command = a.drive(y=1, sprint=True)["command"]
    driven = wait_for(a.motion, lambda m: m.get("command") == command and m.get("consumedY", 0) > 0.9 and
                      m.get("consumerStep", 0) >= m["commandStep"] and m["sprintHeld"] and
                      horizontal(start["position"], m["position"]) > 0.12,
                      "normal movement after synthetic stick input")
    other_during_drive = b.motion()
    assert other_during_drive["command"] == other and abs(other_during_drive["consumedY"]) < 0.001 and not other_during_drive["sprintHeld"], other_during_drive
    assert horizontal(b_start["position"], other_during_drive["position"]) < 0.2, other_during_drive
    assert driven["source"] == "synthetic" and driven["hp"] > 0 and driven["hp"] == start["hp"], driven
    report("drive", before=start, active=driven, other=other_during_drive)

    release = a.drive()["command"]
    released = wait_for(a.motion, lambda m: m.get("command") == release and abs(m.get("consumedY", 1)) < 0.001 and
                        m.get("consumerStep", 0) >= m["commandStep"] and not m["sprintHeld"], "released movement")
    time.sleep(0.6)
    settled = a.motion()
    time.sleep(0.6)
    stopped = a.motion()
    assert horizontal(settled["position"], stopped["position"]) < 0.12, (settled, stopped)
    report("release", released=released, stopped=stopped)

    jump = a.drive(jump=True)["command"]
    up = wait_for(a.motion, lambda m: m.get("command") == jump and m["jumpHeld"] and m["position"][1] > stopped["position"][1] + 0.15,
                  "in-game jump after held input", seconds=6)
    a.drive()
    report("jump", before=stopped, raised=up)
    wait_for(a.motion, lambda m: m["grounded"] and not m["jumpHeld"], "landed after jump release")


def result_for(state, request):
    if state["target"] != request["target"]:
        return None
    return next((row for row in reversed(state["results"])
                 if row["guest"] == request["guest"] and row["offer"] == request["offer"]
                 and row["step"] >= request["queuedStep"]), None)


def check_offer(lab, a, b, *, baseline):
    native = lab.call("native_offer_fixture")
    assert not native["added"] and "own offer from the game" in native["reason"], native
    report("native offer precedence", result=native)
    at = a.position()
    target = lab.spawn_fixture("Enemy_Scavenger_ColdHeights_SnowSabertooth_Tamed", *near(at, x=2, y=0.6))
    try:
        state = lambda: lab.call("offer_state", target=target)
        assert lab.call("offer_fixture", target=target, range=10)["added"]
        initial = wait_for(state, lambda s: s.get("offered") and s.get("owner") == "labbot-test", "live stock verb")
        assert initial["status"] == "Active" and initial["accepts"] == 0, initial
        moved = lab.call("move_fixture", target=target, steps=18, timeout=15)
        assert horizontal(moved["start"], moved["end"]) > 0.2, moved
        moved_state = wait_for(state, lambda s: s.get("offered"), "offer after stock locomotion")
        report("moving stock offer", initial=initial, motion=moved, offered=moved_state)

        a.move_to(*near(moved_state["position"], z=2))
        b.move_to(*near(moved_state["position"], z=30))
        close = wait_for(state, lambda s: s.get("offered"), "offer kept active by near bot")
        try:
            b.accept(target)
        except LabBotError as error:
            assert "out of reach" in str(error) and " m" in str(error), error
        else:
            raise AssertionError("the distant bot could press an unselected prompt")
        # Also exercise the server's independent guard against a fabricated request.
        far_request = b.accept(target, bypass_pick=True)
        far = wait_for(state, lambda s: result_for(s, far_request), "far attempt result")
        report("far acceptance with another bot near", attempt=far_request, result=far)
        if not baseline:
            assert far["accepts"] == 0 and not result_for(far, far_request)["accepted"], far
        elif far["accepts"]:
            report("baseline accepted out of range", offer=close["offer"])

        offered = wait_for(state, lambda s: s.get("offered"), "offer available for stale request")
        wrong = offered["offer"] ^ (1 << 30)
        stale_request = a.accept(target, offer=wrong, bypass_pick=True)
        stale = wait_for(state, lambda s: result_for(s, stale_request), "stale offer attempt")
        assert stale["accepts"] == far["accepts"] and not result_for(stale, stale_request)["accepted"], stale
        report("stale offer refused", result=stale)

        before = wait_for(state, lambda s: s.get("offered"), "offer available for valid request")
        with ThreadPoolExecutor(max_workers=1) as pool, Lab(lab.port, name="ride-fixture-driver") as controller:
            moving = pool.submit(controller.call, "move_fixture", target=target, steps=45, x=-1, timeout=20)
            on_route = wait_for(state, lambda v: v.get("offered") and horizontal(before["position"], v["position"]) > 0.12,
                                "target is moving before the near request")
            near_request = a.accept(target)
            accepted = wait_for(state, lambda s: s.get("accepts", 0) == far["accepts"] + 1 and result_for(s, near_request),
                                "near player invokes offer handler")
            motion = moving.result()
        result = result_for(accepted, near_request)
        assert result["accepted"] and motion["startStep"] <= result["step"] <= motion["endStep"], (result, motion)
        report("near acceptance during locomotion", requestedAt=on_route, result=accepted, motion=motion)

        assert lab.call("offer_fixture", target=target, remove=True)["removed"]
        # This repeats the same guest and offer. Queue it in a later step than the successful request.
        wait_for(state, lambda s: s["status"] == "None" and "offer" not in s and s["step"] > result["step"],
                 "offer and runtime removed")
        removed_request = a.accept(target, offer=near_request["offer"], bypass_pick=True)
        invalid = wait_for(state, lambda s: result_for(s, removed_request), "removed offer request result")
        assert not result_for(invalid, removed_request)["accepted"] and "accepts" not in invalid, invalid
        report("removed offer refused", result=invalid)
    finally:
        lab.destroy(target)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("port", type=int)
    parser.add_argument("--baseline", action="store_true", help="run only offer checks and record baseline far acceptance")
    parser.add_argument("--offers-only", action="store_true", help="skip movement checks but require guarded offers")
    args = parser.parse_args()
    with Lab(args.port, name="ride-evidence") as lab:
        a = fixture_bot(lab, "Ride Alder")
        b = None
        try:
            a.ready()
            b = fixture_bot(lab, "Ride Birch")
            b.ready()
            report("bots joined", a=a.info(), b=b.info())
            input_failure = None
            if args.baseline or args.offers_only:
                # Baseline mode uses an older bot service with no motion probe.
                time.sleep(21)
            else:
                try:
                    check_input(a, b)
                except (AssertionError, LabBotError) as exc:
                    report("input check failed", reason=str(exc))
                    input_failure = exc
                    a.drive()
                    b.drive()
            check_offer(lab, a, b, baseline=args.baseline)
            if input_failure is not None:
                raise input_failure
        finally:
            try:
                a.leave()
            finally:
                if b is not None:
                    b.leave(drop=True)


if __name__ == "__main__":
    try:
        main()
    except (AssertionError, LabBotError) as exc:
        raise SystemExit(str(exc)) from exc
