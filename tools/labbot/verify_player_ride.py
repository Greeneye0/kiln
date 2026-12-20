#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""A player-source ride on a disposable lab WITHOUT the mortal-admission marker (0.2.0-dev.33.20 player carry).

kiln.world admits the bot through the player source there (its in-game player record), as it admits any real player.
Kiln checks landing ground with voxel rays, and the lab's spawn sits on a stone floor it cannot check, so the rider walks
(teleports) out to natural ground first, trying a few spots. At the first spot that allows it the rider boards a stock
Sit seat and gets off voluntarily, then boards again and is thrown off by an admin's `rides end` into Kiln's bounded
recovery. Each exit must leave it standing with its health unchanged and the seat closed. A spot where the voluntary
exit is refused (kiln.log says why) is left after an admin `rides end`; the check fails only if no spot allows it."""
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


def forced(lab, bot, session, before, what):
    command = bot.command(f"rides end {session}")
    report(f"{what} forced end", result=command)
    assert command["found"] and not command["denied"], command
    _, row = closed(lab, bot, session, "forced")
    after = standing(bot)
    report(f"{what} forced exit recovered", attempt=row, motion=after)
    assert after["hp"] == before["hp"], (before, after)


# Kiln's bounded recovery: a 5 s deadline plus up to 1 s to settle. A rider still in recovery is not admitted again.
RECOVERY_SECONDS = 7

FIXTURE = "Enemy_Scavenger_ColdHeights_SnowSabertooth_Tamed"
SPOTS = [(12, 0), (-12, 0), (0, 12), (0, -12), (24, 0), (-24, 0), (0, 24), (0, -24)]


def dismount(lab, bot, session, seconds=20):
    """Ask to get off until Kiln accepts. A voluntary exit first needs checked ground beside the rider; until the look
    ahead finds it the rider stays seated and asks again (docs/re/rider-recovery.md), as a player pressing the key
    again would."""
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

            def carry_open():
                try:
                    return wait_for(lambda: seat(lab, rider), lambda st: st.get("playerCarryAvailable") is True,
                                    "attachments.player available", seconds=RECOVERY_SECONDS * 2)
                except AssertionError as held:
                    report("carry held", error=str(held)[:300])
                    return None

            refusals = []
            for dx, dz in SPOTS:
                remove_fixture()
                x, y, z = before["position"]
                rider.move_to(x + dx, y + 1.5, z + dz)
                try:
                    spot = standing(rider)
                except AssertionError as no_ground:
                    report("spot skipped", spot=[dx, dz], error=str(no_ground)[:300])
                    continue
                if spot["hp"] != before["hp"] or carry_open() is None:
                    report("spot skipped", spot=[dx, dz], motion=spot)
                    continue
                place_fixture()

                # 1. Board, then get off voluntarily: the look ahead must find checked ground beside the mount.
                # A rider still in an earlier ride's recovery is not admitted again: let any recovery finish.
                time.sleep(RECOVERY_SECONDS)
                boards += 1
                ride = board(lab, rider, fixture["target"], boards)
                try:
                    ended, tries = dismount(lab, rider, ride["id"], seconds=6)
                except AssertionError as refused:
                    refusals.append({"spot": [dx, dz], "error": str(refused)})
                    report("voluntary end refused", spot=[dx, dz], error=str(refused))
                    forced(lab, rider, ride["id"], spot, f"spot {dx},{dz} after the refused voluntary exit")
                    continue
                report("voluntary end", spot=[dx, dz], result=ended, asks=len(tries), refusals=sorted(set(tries[:-1])))
                _, row = closed(lab, rider, ride["id"], "voluntary")
                after = standing(rider)
                report("voluntary exit", spot=[dx, dz], attempt=row, motion=after)
                assert after["hp"] == spot["hp"], (spot, after)

                # 2. Board again on the same ground, then an admin ends the ride: a forced exit into the recovery.
                time.sleep(RECOVERY_SECONDS)
                assert carry_open() is not None, "attachments.player did not come back after the voluntary exit"
                boards += 1
                ride = board(lab, rider, fixture["target"], boards)
                forced(lab, rider, ride["id"], after, f"spot {dx},{dz}")
                time.sleep(RECOVERY_SECONDS)
                final = seat(lab, rider)
                report("after the forced exit", playerCarry=final.get("playerCarry"),
                       available=final.get("playerCarryAvailable"))
                assert final.get("playerCarryAvailable") is True, final
                break
            else:
                raise AssertionError(f"no spot allowed a voluntary exit: {refusals}")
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
