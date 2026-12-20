#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""A player-source ride on a disposable lab WITHOUT the mortal-admission marker (0.2.0-dev.33.20 player carry).

kiln.world admits the bot through the player source there (its in-game player record), as it admits any real player.
The rider boards a stock Sit seat, gets off voluntarily, boards again and is thrown off by an admin's `rides end`:
each exit must leave it standing on the ground with its health unchanged and the seat closed."""
import argparse
import os
import time

from labbot import Lab, LabBotError
from verify_ride_inputs import fixture_bot, near, report, wait_for


def seat(lab, bot):
    return lab.call("seat_state", id=bot.id)


def last(state):
    return state["attempts"][-1] if state["attempts"] else None


def standing(bot):
    return wait_for(bot.motion, lambda m: m["ready"] and not m["spawning"] and m["grounded"] and m["hp"] > 0,
                    "rider standing on the ground", seconds=65)


def board(lab, bot, target, count):
    wait_for(lambda: lab.call("offer_state", target=target), lambda s: s.get("offered"), "Sit offer available")
    bot.accept(target)
    active = wait_for(lambda: seat(lab, bot), lambda s: len(s["attempts"]) == count and
                      last(s)["status"] in ("Active", "Ended", "Refused"), "board attempt settles", seconds=30)
    attempt = last(active)
    report("board", attempt=attempt, playerCarry=active.get("playerCarry"), attached=active["attachmentInstalled"])
    assert attempt["initial"] == "Boarding" and attempt["status"] == "Active", active
    assert active["attachmentInstalled"] and active["held"] != "None", active
    return attempt


def dismount(lab, bot, session):
    """Ask to get off until Kiln accepts. A voluntary exit first needs checked ground beside the rider; until the look
    ahead finds it the rider stays seated and asks again (docs/re/rider-recovery.md), as a player pressing the key
    again would."""
    tries = []
    end = time.monotonic() + 20
    while True:
        reply = lab.call("seat_end", id=bot.id, session=session)
        tries.append(reply["reason"])
        if reply["status"] in ("Exiting", "Ended") or reply["reason"] == "Voluntary":
            return reply, tries
        assert reply["status"] == "Active", reply
        if time.monotonic() >= end:
            raise AssertionError(f"voluntary exit never accepted after {len(tries)} asks: {reply}")
        time.sleep(0.25)


def closed(lab, bot, session, reason):
    def ended():
        state = seat(lab, bot)
        row = next(a for a in state["attempts"] if a["id"] == session)
        return state, row
    state, row = wait_for(ended, lambda v: v[1]["status"] == "Ended" and not v[0]["attachmentInstalled"] and
                          v[0]["held"] == "None", f"{reason} exit closes the seat", seconds=30)
    return state, row


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("port", type=int, nargs="?", default=int(os.environ.get("KILN_LAB_PORT") or 0),
                        help="the lab port (default $KILN_LAB_PORT, as tools/run lab sets it)")
    args = parser.parse_args()
    if not args.port:
        parser.error("no lab port")
    with Lab(args.port, name="player-ride") as lab:
        rider = fixture_bot(lab, "Ride Rowan", group="admin")
        target = None
        fixture_installed = False
        try:
            rider.ready()
            rider.look(yaw=180, pitch=0)
            rider.drive()
            before = standing(rider)
            first = seat(lab, rider)
            report("admission row", playerCarry=first.get("playerCarry"), available=first.get("playerCarryAvailable"))
            assert first.get("playerCarryAvailable") is True, first

            target = lab.spawn_fixture("Enemy_Scavenger_ColdHeights_SnowSabertooth_Tamed",
                                       *near(rider.position(), x=2, y=0.6))
            assert lab.call("seat_fixture", target=target)["added"]
            fixture_installed = True

            # 1. Board, then get off voluntarily: the look ahead finds ground beside the mount.
            ride = board(lab, rider, target, 1)
            ended, tries = dismount(lab, rider, ride["id"])
            report("voluntary end", result=ended, asks=len(tries), refusals=sorted(set(tries[:-1])))
            state, row = closed(lab, rider, ride["id"], "voluntary")
            after = standing(rider)
            report("voluntary exit", attempt=row, motion=after)
            assert after["hp"] == before["hp"], (before, after)

            # 2. Board again, then an admin ends the ride: a forced exit into Kiln's bounded recovery.
            ride = board(lab, rider, target, 2)
            command = rider.command(f"rides end {ride['id']}")
            report("forced end", result=command)
            assert command["found"] and not command["denied"], command
            state, row = closed(lab, rider, ride["id"], "forced")
            after = standing(rider)
            report("forced exit recovered", attempt=row, motion=after)
            assert after["hp"] == before["hp"], (before, after)
        finally:
            try:
                if target is not None:
                    try:
                        if fixture_installed:
                            lab.call("seat_fixture", target=target, remove=True)
                    finally:
                        lab.destroy(target)
            finally:
                rider.leave()


if __name__ == "__main__":
    try:
        main()
    except (AssertionError, LabBotError) as exc:
        raise SystemExit(str(exc)) from exc
