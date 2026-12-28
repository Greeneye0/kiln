#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Furniture that holds items is saved as one of the game's own storage boxes (docs/re/saves.md). Does the game alone keep
such a box whole: the item of a cabinet as its UsedItem, and more or fewer slots than the box has by itself?

    tools/run lab <worktree> --name furniture-boxes --build --no-start --mod mods/tests/furniture-boxes-test \\
        --timeout 900 --out <dir> -- python3 -I mods/tests/furniture-boxes-test/drive.py

A lab with a new world and no player. It starts the server five times, so on a Linux runner (on Windows a driver can't start it again).
  1  Kiln, the boxes with the cabinets' slots: places four boxes in a base, a different stack in every slot, saves, is killed.
  2  the game WITHOUT Kiln (its dinput8.dll is moved away): until it wrote the world itself, then a clean stop.
  3  the game without Kiln again, now from its own save.
  4  Kiln, the boxes as the game has them: counts, saves, is killed.
  5  Kiln, the boxes with the cabinets' slots again: counts, saves, counts.
Every stack must be there in every look, in its slot, each box once, with the item it was placed with. Its mark "new" (ItemStateFlag.IsNew) isn't compared:
the game never saves it, and takes it off everything in its own chests too when a world loads.
drive.py --judge <dir> judges the looks of an earlier lab again, without a server.
Prints PASS/FAIL/INFO lines and "RESULT passed" (exit 0), "RESULT failed" (1) or "RESULT incomplete" (3: the lab didn't get
as far as asking the question).
"""
import json
import os
import re
import shutil
import signal
import struct
import subprocess
import sys
import time
from pathlib import Path

JUDGE = Path(sys.argv[2]) if sys.argv[1:2] == ["--judge"] else None
IS_NEW = 1 << 6  # ItemStateFlag.IsNew
lab, out = Path(os.environ.get("KILN_LAB_DIR", ".")), Path(os.environ.get("KILN_LAB_OUT", "."))
klog, data, world = lab / "kiln/logs/kiln.log", lab / "kiln/data/furniture-boxes-test", lab / "savegame/world0.ksd"
proxy, away = lab / "dinput8.dll", lab / "dinput8.dll.away"
results = {"PASS": 0, "FAIL": 0}


class Incomplete(Exception):
    """The lab didn't get as far as asking the question."""


def say(*what):
    print(time.strftime("%H:%M:%S"), *what, flush=True)


def check(ok, what):
    results["PASS" if ok else "FAIL"] += 1
    say("PASS" if ok else "FAIL", what)


def ctl(op):
    return subprocess.run([os.environ["KILN_LAB_CTL"], op], stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, text=True)


def revision():
    head = world.read_bytes()[:0x24] if world.exists() else b""
    return struct.unpack_from("<I", head, 0x1C)[0] if head[:4] == b"SV2C" else None


def until(what, seconds, holds):
    end = time.time() + seconds
    while not (got := holds()):
        if time.time() > end:
            raise Incomplete(f"{what}: not within {seconds} s")
        if not re.search(r"\d", ctl("pid").stdout):
            raise Incomplete(f"{what}: the server is gone")
        time.sleep(0.5)
    return got


def begin(number):
    say(f"== start {number}")
    if (started := ctl("start")).returncode:
        raise Incomplete(f"the server didn't start: {started.stdout[-1500:]}")


def end(number, kill=False):
    """kill: as a crash would, so what is on disk stays what the last world save wrote."""
    if kill and (p := re.search(r"\d+", ctl("pid").stdout)):
        os.kill(int(p[0]), signal.SIGKILL)
        time.sleep(1)
    ctl("stop")  # also the Wine processes a killed server leaves
    if klog.exists():
        shutil.move(klog, out / f"kiln-start{number}.log")
    if world.exists():
        shutil.copy(world, out / f"world-after-{number}.ksd")


def with_kiln(number, place, slots, kill):
    data.mkdir(parents=True, exist_ok=True)
    (data / "task.json").write_text(json.dumps({"start": number, "place": place, "slots": slots}))
    begin(number)
    look = data / f"look-{number}.json"
    until("the mod's look", 150, look.exists)
    told = json.loads(look.read_text())
    shutil.copy(look, out / look.name)
    if "error" in told:
        raise Incomplete(told["error"])
    end(number, kill)
    say(f"INFO the world on disk is revision {revision()}, the mod's save was {told['saved']}")
    return told


def without_kiln(number):
    before = revision()
    proxy.rename(away)
    try:
        begin(number)
        until("the game writes the world by itself", 200, lambda: revision() not in (None, before))
        end(number)
    finally:
        away.rename(proxy)
    if (out / f"kiln-start{number}.log").exists():
        raise Incomplete("Kiln ran in a start that was meant to be without it")
    say(f"INFO the game alone took the world from revision {before} to {revision()}")


def compare(want, told, number):
    for when in ("first", "later"):
        for name, boxes in want.items():
            got, what = told[when][name], f"start {number}, {'before' if when == 'first' else 'after'} its save, {name}"
            check(len(got) == 1, f"{what}: there once (found {len(got)})")
            if len(got) != 1:
                continue
            had, has = ([(*s[:5], s[5] & ~IS_NEW, *s[6:]) for s in b["stacks"]] for b in (boxes[0], got[0]))
            lost, new = sorted(set(had) - set(has)), sorted(set(has) - set(had))
            check(had == has, f"{what}: {len(has)} of {len(had)} stacks as they were, in {got[0]['slots']} slots" + (f"; missing {lost[:4]}, new {new[:4]}" if had != has else ""))
            check(boxes[0]["used_item"] == got[0]["used_item"], f"{what}: placed with item {got[0]['used_item']}")


def judge():
    looks = {n: json.loads((JUDGE / f"look-{n}.json").read_text()) for n in (1, 4, 5)}
    for n in (4, 5):
        compare(looks[1]["later"], looks[n], n)


def main():
    want = with_kiln(1, place=True, slots=True, kill=True)["later"]
    for name, slots in (("8 in 16", 8), ("plain 24", 24), ("48 in 56", 48), ("120 in 72", 120)):
        got = want[name]
        if len(got) != 1 or got[0]["slots"] != slots or len(got[0]["stacks"]) != slots:
            raise Incomplete(f"{name} is not one full box of {slots} slots: {[(b['slots'], len(b['stacks'])) for b in got]}")
    if want["48 in 56"][0]["used_item"] in (None, 0, want["plain 24"][0]["used_item"]):
        raise Incomplete("the boxes don't carry the cabinet's item")
    without_kiln(2)
    without_kiln(3)
    compare(want, with_kiln(4, place=False, slots=False, kill=True), 4)
    compare(want, with_kiln(5, place=False, slots=True, kill=False), 5)


try:
    judge() if JUDGE else main()
    code, word = (1, "failed") if results["FAIL"] or not results["PASS"] else (0, "passed")
except Incomplete as e:
    say("INFO", e)
    code, word = 3, "incomplete"
finally:
    if not JUDGE:
        ctl("stop")
say(f"RESULT {word}: {results['PASS']} passed, {results['FAIL']} failed")
sys.exit(code)
