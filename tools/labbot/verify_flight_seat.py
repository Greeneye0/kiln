#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Exercise guarded flying RideSeats (hover, momentum, controlled landing, forced recovery) on a disposable lab.

Positive paths require a disposable lab server armed with BOTH:
  - kiln/data/kiln.world/rider-mortal-admission-lab
  - kiln/data/kiln.creature_control/ridden-flight-lab

Pass --expect-closed to verify fail-closed refusal when ridden-flight-lab or flight qualification is absent.
"""
import argparse
import math
import time

from labbot import Lab, LabBotError
from verify_ride_inputs import check_seat_sample, fixture_bot, horizontal, near, report, wait_for


def spawn_height(template):
    return 0.2 if "Dragon" in template else 4.0


def wait_bot_ready(bot):
    bot.look(yaw=90, pitch=0)
    bot.drive()
    return wait_for(
        bot.motion,
        lambda m: m["ready"] and not m["spawning"] and m["grounded"] and m["hp"] > 0,
        "mortal bot ready on the ground",
        seconds=65,
    )


def speed_of(velocity):
    if not (isinstance(velocity, list) and len(velocity) == 3 and
            all(type(v) in (float, int) and math.isfinite(v) for v in velocity)):
        raise AssertionError(f"missing or invalid body velocity: {velocity!r}")
    return math.hypot(*velocity)


def run_closed(lab, rider, template, mode):
    target = lab.spawn_fixture(template, *near(rider.position(), x=2, y=spawn_height(template)))
    fixture_installed = False
    try:
        installed = lab.call(
            "seat_fixture",
            target=target,
            flight=mode,
            range=12,
            horizontal=6,
            climb=4,
            acceleration=20,
            ceiling=20,
        )
        assert installed["added"], installed
        fixture_installed = True
        offer = lambda: lab.call("offer_state", target=target)
        wait_for(offer, lambda s: s.get("offered"), "Sit offer installed for closed flight check")
        request = rider.accept(target)
        read_seat = lambda: check_seat_sample(lab.call("seat_state", id=rider.id), request, closed=True)
        current = wait_for(
            read_seat,
            lambda s: s["attempts"] and s["attempts"][-1]["status"] in ("Ended", "Refused"),
            "closed flight seat refusal or rollback",
        )
        attempt = current["attempts"][-1]
        assert attempt["reason"] in ("Unavailable", "AuthorityLost", "ProtectionUnavailable"), attempt
        report("closed flight seat", mode=mode, attempt=attempt, state=current)
    finally:
        try:
            if fixture_installed:
                lab.call("seat_fixture", target=target, remove=True)
        finally:
            lab.destroy(target)


def run_positive_session(lab, rider, admin, template, mode, *, defaults, forced_exit):
    base = rider.position()
    target = lab.spawn_fixture(template, *near(base, x=2.0, y=spawn_height(template)))
    fixture_installed = False
    try:
        fixture = {"target": target, "flight": mode, "range": 12}
        if not defaults:
            fixture.update(horizontal=6, climb=4, acceleration=20, ceiling=20)
            if mode == "momentum":
                fixture.update(deceleration=2, turnRate=90)
        installed = lab.call("seat_fixture", **fixture)
        assert installed["added"], installed
        fixture_installed = True

        offer = lambda: lab.call("offer_state", target=target)
        wait_for(offer, lambda s: s.get("offered"), f"Sit offer installed for {mode} flyer")

        request = rider.accept(target)
        session_id = None

        def read_seat():
            return check_seat_sample(lab.call("seat_state", id=rider.id), request, session=session_id)

        active = wait_for(
            read_seat,
            lambda s: s["attempts"] and s["attempts"][-1]["status"] == "Active",
            f"active {mode} flight seat",
            seconds=15,
        )
        session_id = active["attempts"][-1]["id"]
        assert active["attachmentInstalled"], active
        assert "Movement" in (active.get("held") or "") and "Glider" in (active.get("held") or ""), active

        # Wait until airborne (handles both already-flying vultures and grounded dragon takeoff).
        airborne = wait_for(
            read_seat,
            lambda s: s["attempts"][-1]["status"] == "Active" and s.get("bodyFlying") is True,
            f"{mode} flyer airborne",
            seconds=15,
        )
        start_pos = airborne["bodyPosition"]
        report(f"{mode} boarded", session=session_id, start=start_pos, state=airborne)

        # Fresh camera look + forward + climb input.
        rider.look(yaw=90, pitch=0)
        rider.drive(y=1.0, jump=True)
        moved = wait_for(
            read_seat,
            lambda s: s["attempts"][-1]["status"] == "Active"
            and s.get("bodyPosition") is not None
            and horizontal(start_pos, s["bodyPosition"]) > 0.6
            and s["bodyPosition"][0] - start_pos[0] > 0.5
            and s["bodyPosition"][1] - start_pos[1] > 0.4,
            f"{mode} flyer responds to move/look/climb",
            seconds=10,
        )
        peak_pos = moved["bodyPosition"]

        # Descend input (Sneak held) lowers altitude cleanly.
        rider.drive(y=0.0, sneak=True)
        descended = wait_for(
            read_seat,
            lambda s: s["attempts"][-1]["status"] == "Active"
            and s.get("bodyPosition") is not None
            and peak_pos[1] - s["bodyPosition"][1] > 0.3,
            f"{mode} flyer responds to descend",
            seconds=10,
        )

        # Fresh neutral idle settles hover or coasts momentum without losing session.
        rider.drive()
        time.sleep(0.9)
        settled = read_seat()
        assert settled["attempts"][-1]["status"] == "Active", settled
        idle_speed = speed_of(settled.get("bodyVelocity"))
        if mode == "hover":
            assert idle_speed < 0.6, settled
        report(
            f"{mode} flight controls",
            session=session_id,
            dx=round(peak_pos[0] - start_pos[0], 3),
            climb=round(peak_pos[1] - start_pos[1], 3),
            descend=round(peak_pos[1] - descended["bodyPosition"][1], 3),
            idleSpeed=round(idle_speed, 3),
        )

        if forced_exit:
            # Forced operator exit at altitude revokes authority immediately and runs bounded recovery.
            cmd = admin.command(f"rides end {session_id}")
            assert cmd["found"] and cmd["done"], cmd
            ended = wait_for(
                read_seat,
                lambda s: s["attempts"][-1]["status"] == "Ended",
                f"forced recovery exit for {mode} flight seat",
                seconds=25,
            )
            assert ended["attempts"][-1]["reason"] == "Forced", ended
            assert not ended["attachmentInstalled"] and not ended["slotInstalled"] and ended["held"] == "None", ended
            motion = wait_for(rider.motion, lambda m: m["hp"] > 0 and m["grounded"], "rider survived forced air exit", seconds=20)
            report(f"{mode} forced exit", session=session_id, ended=ended["attempts"][-1], motion=motion)
        else:
            # Voluntary exit executes controlled landing first, then releases seat cleanly.
            end_reply = lab.call("seat_end", session=session_id)
            assert (end_reply["status"] == "Active" and end_reply["reason"] == "Voluntary") or end_reply["status"] in ("Exiting", "Ended"), end_reply
            ended = wait_for(
                read_seat,
                lambda s: s["attempts"][-1]["status"] == "Ended",
                f"controlled landing voluntary exit for {mode} flight seat",
                seconds=40,
            )
            assert ended["attempts"][-1]["reason"] == "Voluntary", ended
            assert not ended["attachmentInstalled"] and not ended["slotInstalled"] and ended["held"] == "None", ended
            assert ended.get("bodyGrounded") is True, ended
            motion = wait_for(rider.motion, lambda m: m["hp"] > 0 and m["grounded"], "rider safe on foot after landing", seconds=15)
            report(f"{mode} voluntary landing", session=session_id, endReply=end_reply, ended=ended["attempts"][-1], motion=motion)
    finally:
        try:
            try:
                rider.drive()
            finally:
                if fixture_installed:
                    lab.call("seat_fixture", target=target, remove=True)
        finally:
            lab.destroy(target)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("port", type=int)
    parser.add_argument("--template", default="Enemy_Vulture_Hover_Roaming_Coldheights")
    parser.add_argument("--mode", choices=("both", "hover", "momentum"), default="both")
    parser.add_argument("--defaults", action="store_true", help="use declared kiln:movementProfiles defaults")
    parser.add_argument("--expect-closed", action="store_true", help="verify S4 / flight gate refuses boarding")
    args = parser.parse_args()

    with Lab(args.port, name="flight-seat") as lab:
        rider = fixture_bot(lab, "Air Alder")
        admin = None
        try:
            rider.ready()
            wait_bot_ready(rider)
            if args.expect_closed:
                modes = ("hover", "momentum") if args.mode == "both" else (args.mode,)
                for mode in modes:
                    run_closed(lab, rider, args.template, mode)
                return

            admin = fixture_bot(lab, "Air Marshal", group="admin")
            admin.ready()
            wait_bot_ready(admin)

            if args.mode in ("both", "hover"):
                run_positive_session(lab, rider, admin, args.template, "hover", defaults=args.defaults, forced_exit=False)
            if args.mode in ("both", "momentum"):
                run_positive_session(lab, rider, admin, args.template, "momentum", defaults=args.defaults, forced_exit=True)
        finally:
            try:
                rider.leave()
            finally:
                if admin is not None:
                    admin.leave()


if __name__ == "__main__":
    try:
        main()
    except (AssertionError, LabBotError) as exc:
        raise SystemExit(str(exc)) from exc
