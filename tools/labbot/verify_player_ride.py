#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""A player-source ride on a disposable lab WITHOUT the mortal-admission marker (0.2.0-dev.33.21 player carry).

kiln.world admits the bot through the player source there (its in-game player record), as it admits any real player.
The rider boards a stock Sit seat and gets off voluntarily: getting off needs no ground check, so it must be allowed at
the first ask even on the lab's stone spawn floor, and it may board again at once. An admin's `rides end` then throws it
off into Kiln's bounded recovery: set down at the best nearby spot, or released where it is when there is none (the
stone floor has no voxel ground). Each exit must leave it standing with no health lost to a fall, the seat closed and
riding still open (a forced exit holds nobody), so it boards a third time and gets off. The sabertooth fixture's AI is
back the moment a ride ends and it may bite: its hits are counted apart (fall protection never blocks a bite)."""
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
    accepted = bot.accept(target)
    try:
        active = wait_for(lambda: seat(lab, bot), lambda s: len(s["attempts"]) == count and
                          last(s)["status"] in ("Active", "Ended", "Refused"), "board attempt settles", seconds=30)
    except AssertionError:
        # No attempt: the accept never reached the seat. The offer's own state says why (a declined accept shows as a
        # "server guard" result).
        report("board without an attempt", accept=accepted, offer=lab.call("offer_state", target=target),
               motion=bot.motion())
        raise
    attempt = last(active)
    report("board", attempt=attempt, playerCarry=active.get("playerCarry"), attached=active["attachmentInstalled"])
    assert attempt["initial"] == "Boarding" and attempt["status"] == "Active", active
    assert active["attachmentInstalled"] and active["held"] != "None", active
    return attempt


def trace(bot, seconds):
    """The rider's health, height and ground contact through an exit, sampled every 0.25 s (a drop shows when and how)."""
    rows = []
    end = time.monotonic() + seconds
    start = time.monotonic()
    while time.monotonic() < end:
        m = bot.motion()
        pos = m.get("position") or [None, None, None]
        rows.append((round(time.monotonic() - start, 2), m.get("hp"), m.get("grounded"),
                     None if pos[1] is None else round(pos[1], 2)))
        time.sleep(0.25)
    return rows


def hits_mark(lab, bot):
    """The step from which health_kept counts the bot's hits."""
    return lab.call("bot_hits", id=bot.id)["step"]


def health_kept(lab, bot, mark, start_hp, now, mount, what):
    """No fall took health and no one but the mount bit; whatever else is gone went to the mount's own hits."""
    hits = [h for h in lab.call("bot_hits", id=bot.id)["hits"] if h["step"] >= mark]
    report(f"{what} health", hp=[start_hp, now["hp"]], mount=mount, hits=hits)
    falls = [h for h in hits if h["kind"] == "fall" and h["after"] < h["before"]]
    others = [h for h in hits if h["kind"] == "hit" and h["attacker"] != mount]
    assert not falls and not others, ("health lost to a fall or to something other than the mount", hits)
    bitten = sum(h["before"] - h["after"] for h in hits if h["kind"] == "hit")
    assert now["hp"] >= start_hp - bitten, ("health lost with no hit to show for it", start_hp, now, hits)


def forced(lab, bot, session, before, what, mount, mark, after_exit=None):
    report(f"{what} before the forced end", motion=bot.motion())
    command = bot.command(f"rides end {session}")
    report(f"{what} forced end", result=command)
    assert command["found"] and not command["denied"], command
    state, row = closed(lab, bot, session, "forced")
    # A forced exit holds nobody: riding stays open while Kiln sets the rider down (or releases it where it is).
    report(f"{what} right after the forced exit", playerCarry=state.get("playerCarry"),
           available=state.get("playerCarryAvailable"))
    assert state.get("playerCarryAvailable") is True, state
    if after_exit:
        after_exit()
    report(f"{what} forced exit trace", rows=trace(bot, 9))
    after = standing(bot)
    report(f"{what} forced exit recovered", attempt=row, motion=after)
    health_kept(lab, bot, mark, before["hp"], after, mount, f"{what} forced exit")


# Kiln's bounded recovery: a 5 s deadline plus up to 1 s to settle. Released where it is, the rider keeps fall
# protection until the game has it on the ground (at most 5 s once off). Only a rider Kiln is still placing after a
# forced exit waits before it boards again.
RECOVERY_SECONDS = 8

FIXTURE = "Enemy_Scavenger_ColdHeights_SnowSabertooth_Tamed"


def dismount(lab, bot, session, seconds=6):
    """Ask to get off until Kiln accepts (it should at the first ask: there is no ground check)."""
    tries = []
    end = time.monotonic() + seconds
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
    parser.add_argument("--wander", type=float, default=0,
                        help="seconds to wait after the first exit before boarding again (the freed mount wanders)")
    parser.add_argument("--clear-after-forced", action="store_true",
                        help="remove the mount right after the forced exit (whatever then hurts the rider is not it)")
    args = parser.parse_args()
    if not args.port:
        parser.error("no lab port")
    with Lab(args.port, name="player-ride") as lab:
        rider = fixture_bot(lab, "Ride Rowan", group="admin")
        fixture = {"target": None, "installed": False}
        boards = 0

        def place_fixture():
            target = lab.spawn_fixture(FIXTURE, *near(rider.position(), x=2, y=0.6))
            fixture["target"] = target
            assert lab.call("seat_fixture", target=target)["added"]
            fixture["installed"] = True

        def remove_fixture():
            target = fixture["target"]
            if target is None:
                return
            try:
                if fixture["installed"]:
                    lab.call("seat_fixture", target=target, remove=True)
            finally:
                fixture["target"], fixture["installed"] = None, False
                lab.destroy(target)

        try:
            rider.ready()
            rider.look(yaw=180, pitch=0)
            rider.drive()
            before = standing(rider)
            first = seat(lab, rider)
            report("admission row", playerCarry=first.get("playerCarry"), available=first.get("playerCarryAvailable"))
            assert first.get("playerCarryAvailable") is True, first

            place_fixture()

            # 1. Board, then get off voluntarily, right here on the stone spawn floor.
            boards += 1
            mark, mount = hits_mark(lab, rider), fixture["target"].entity
            ride = board(lab, rider, fixture["target"], boards)
            ended, tries = dismount(lab, rider, ride["id"])
            report("voluntary end", result=ended, asks=len(tries))
            assert len(tries) == 1, tries
            _, row = closed(lab, rider, ride["id"], "voluntary")
            after = standing(rider)
            report("voluntary exit", attempt=row, motion=after)
            assert row["reason"] == "Voluntary", row
            health_kept(lab, rider, mark, before["hp"], after, mount, "voluntary exit")
            again = seat(lab, rider)
            report("after the voluntary exit", playerCarry=again.get("playerCarry"),
                   available=again.get("playerCarryAvailable"))
            assert again.get("playerCarryAvailable") is True, again

            # 2. Board again (at once, or after the freed mount wandered), then an admin ends the ride: a forced exit into
            # Kiln's bounded recovery.
            if args.wander:
                time.sleep(args.wander)
            boards += 1
            start, mark, mount = rider.motion(), hits_mark(lab, rider), fixture["target"].entity
            ride = board(lab, rider, fixture["target"], boards)
            forced(lab, rider, ride["id"], start, "second ride", mount, mark,
                   after_exit=remove_fixture if args.clear_after_forced else None)
            time.sleep(RECOVERY_SECONDS)
            final = seat(lab, rider)
            report("after the forced exit", playerCarry=final.get("playerCarry"),
                   available=final.get("playerCarryAvailable"))
            assert final.get("playerCarryAvailable") is True, final

            # 3. Riding is still open after a forced exit on ground Kiln could not check: board and get off again.
            if fixture["target"] is None:
                place_fixture()
                boards = 0  # the seat's attempts are per body: a new mount starts its own list
            boards += 1
            start, mark, mount = rider.motion(), hits_mark(lab, rider), fixture["target"].entity
            ride = board(lab, rider, fixture["target"], boards)
            ended, tries = dismount(lab, rider, ride["id"])
            report("third ride voluntary end", result=ended, asks=len(tries))
            assert len(tries) == 1, tries
            _, row = closed(lab, rider, ride["id"], "voluntary")
            report("third ride exit trace", rows=trace(rider, 6))
            last_motion = standing(rider)
            report("third ride exit", attempt=row, motion=last_motion)
            health_kept(lab, rider, mark, start["hp"], last_motion, mount, "third ride exit")
        finally:
            try:
                remove_fixture()
            finally:
                rider.leave()


if __name__ == "__main__":
    try:
        main()
    except (AssertionError, LabBotError) as exc:
        raise SystemExit(str(exc)) from exc
