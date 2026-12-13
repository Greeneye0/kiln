#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Exercise the guarded ground seat through a stock Sit offer on a disposable lab."""
import argparse

from labbot import Lab, LabBotError
from verify_ride_inputs import check_seat_sample, fixture_bot, near, report, wait_for


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("port", type=int)
    args = parser.parse_args()
    with Lab(args.port, name="seat-rollback") as lab:
        a = fixture_bot(lab, "Seat Alder")
        b = None
        target = None
        fixture_installed = False
        try:
            a.ready()
            b = fixture_bot(lab, "Seat Birch")
            b.ready()
            for bot in (a, b):
                bot.look(yaw=180, pitch=0)
                bot.drive()
                wait_for(bot.motion, lambda m: m["ready"] and not m["spawning"] and m["grounded"] and m["hp"] > 0,
                         "mortal bot ready on the ground", seconds=65)

            target = lab.spawn_fixture("Enemy_Scavenger_ColdHeights_SnowSabertooth_Tamed", *near(a.position(), x=2, y=0.6))
            assert lab.call("seat_fixture", target=target)["added"]
            fixture_installed = True
            state = lambda: lab.call("offer_state", target=target)
            offered = wait_for(state, lambda s: s.get("offered"), "Sit offer installed")
            assert offered["verb"] == 0xDFB7E778, offered
            b.move_to(*near(offered["position"], z=1.5))
            for count, bot in enumerate((a, b, a), 1):
                wait_for(state, lambda s: s.get("offered"), "Sit offer available")
                request = bot.accept(target)
                read_seat = lambda: check_seat_sample(lab.call("seat_state", id=bot.id), request,
                                                      count=count, closed=True)
                current = wait_for(read_seat, lambda s: len(s["attempts"]) == count and
                                   s["attempts"][-1]["status"] in ("Ended", "Refused"), "terminal board attempt")
                report("board rollback", request=request, result=current)
                attempt = current["attempts"][-1]
                assert attempt["initial"] == "Boarding" and attempt["status"] == "Ended", attempt
                assert attempt["reason"] == "ProtectionUnavailable", attempt
                assert len({row["id"] for row in current["attempts"]}) == count, current

            command = b.command(f"rides end {attempt['id']}")
            report("unauthorized forced end", result=command)
            assert command["found"] and command["denied"], command
        finally:
            try:
                if target is not None:
                    try:
                        if fixture_installed:
                            lab.call("seat_fixture", target=target, remove=True)
                    finally:
                        lab.destroy(target)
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
