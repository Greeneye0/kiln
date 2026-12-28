#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Furniture the game already has holds items (docs/kiln/modding/world-blocks.md, "Furniture the game already has"): is every stack there in every way a world
can go on? With the mod, without it, without Kiln, on the last released Kiln, and with the mod again; filled, emptied and filled again; copied, removed and
undone; and with the server killed while it saves.

    tools/run lab <worktree> --name furniture-holds --build --no-start --mod mods/tests/furniture-holds-test/rules --mod mods/tests/furniture-holds-test/count \\
        --timeout 1400 --out <dir> -- python3 -I mods/tests/furniture-holds-test/drive.py

A lab with a new world and one bot. Two mods: "rules" gives cabinets 48 slots, shelves 8, cupboards 120, and a bath a place to sit; "count" places, fills and
counts, and knows nothing of the rules. On a Linux runner, since it starts the server again and again:
  1     both: places the pieces, fills them, saves, is killed
  2, 3  both: a filled one is emptied, an empty one filled, and back; a clean stop, a kill
  4     Kiln without the rules: the filled pieces are the game's storage boxes. A bot opens one, takes a stack out and puts it back
  5     the game without Kiln (its dinput8.dll is moved away), until it wrote the world itself
  6     the last released Kiln (pipeline/checks/last-release.toml) without the rules
  7     both: they are themselves again. A bot opens one, takes a stack out and puts it back, and sits in the bath; one is copied, one removed and undone
  8-11  both: each time items change, a save is asked for and the server killed 0, 50 and 300 ms later. The next start finds the world as it was before the
        change or after it, all of it
A stack is compared by slot, item, count, level, rarity and state, without the mark "new", which the game never saves.
drive.py --judge <dir> judges the looks of an earlier lab again, without a server.
Prints PASS/FAIL/INFO lines and "RESULT passed" (exit 0), "RESULT failed" (1) or "RESULT incomplete" (3)."""
import hashlib
import json
import os
import re
import shutil
import signal
import struct
import subprocess
import sys
import time
import tomllib
import urllib.request
import zipfile
from pathlib import Path

JUDGE = Path(sys.argv[2]) if sys.argv[1:2] == ["--judge"] else None
IS_NEW = 1 << 6  # ItemStateFlag.IsNew
RULES, COUNT = "furniture-rules-test", "furniture-count-test"
CABINET, SHELF, CUPBOARD = "Prop_Decoration_T1_Cabinet_Carved_Wooden_Large", "Prop_Decoration_T1_Shelf_Carved_Wooden", "Prop_Decoration_T2_Cupboard_Large_Ornamented_Wooden"
PIECES = {"full": CABINET, "one": CABINET, "empty": CABINET, "named": CABINET, "shelf": SHELF, "big": CUPBOARD, "plain": "Prop_Storage_24_T1_Box",
          "tub": "Prop_Decoration_Comfort2_T1_BathroomTub"}
SLOTS = {"full": 48, "one": 48, "empty": 48, "named": 48, "shelf": 8, "big": 120, "plain": 24}
DIES = {8: 0.0, 9: 0.05, 10: 0.3}
STARTS = {
    1: [f"place {n} {item}" for n, item in PIECES.items()] + ["fill full 0", "fill one 0", "empty one 1", "rename named Supplies", "fill shelf 0", "fill big 0", "fill plain 0", "save", "look b"],
    2: ["look a", "empty one", "fill empty 5", "save", "look b"],
    3: ["look a", "fill one 3", "empty empty", "save", "look b"],
    4: ["look a", "use full", "carry full", "save", "look b"],
    6: ["look a", "save", "look b"],
    7: ["look a", "use full", "carry full", "use tub", "look b", "copy full", "look c", "remove shelf", "undo shelf", "look d", "save", "look e"],
    8: ["look a", "empty full 20", "fill empty 7", "look b", "save-and-die"],
    9: ["look a", "fill full 0", "empty empty", "look b", "save-and-die"],
    10: ["look a", "empty full", "fill empty 0", "look b", "save-and-die"],
    11: ["look a", "save", "look b"],
}
lab, out = Path(os.environ.get("KILN_LAB_DIR", ".")), Path(os.environ.get("KILN_LAB_OUT", "."))
kiln, world = lab / "kiln", lab / "savegame/world0.ksd"
klog, data, proxy = kiln / "logs/kiln.log", kiln / "data" / COUNT, lab / "dinput8.dll"
aside = lab / "aside"
results = {"PASS": 0, "FAIL": 0}
told = {}
starts = {}
exit_file = kiln / "state/exit-code.txt"  # the keeper replaces this after each Wine process exits


class Incomplete(Exception):
    """The lab didn't get as far as asking the question."""


def say(*what):
    print(time.strftime("%H:%M:%S"), *what, flush=True)


def check(ok, what):
    results["PASS" if ok else "FAIL"] += 1
    say("PASS" if ok else "FAIL", what)


# ---- the server ----------------------------------------------------------------------------------------------------------

def ctl(op):
    return subprocess.run([os.environ["KILN_LAB_CTL"], op], stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, text=True)


def pid():
    found = re.search(r"\d+", ctl("pid").stdout)
    return int(found[0]) if found else None


def revision():
    head = world.read_bytes()[:0x24] if world.exists() else b""
    return struct.unpack_from("<I", head, 0x1C)[0] if head[:4] == b"SV2C" else None


def until(what, seconds, holds, every=0.5, alive=lambda: pid() is not None):
    end, looked = time.time() + seconds, 0.0
    while not (got := holds()):
        if time.time() > end:
            raise Incomplete(f"{what}: not within {seconds} s")
        if time.time() - looked > 2:
            looked = time.time()
            if not alive():
                raise Incomplete(f"{what}: the server is gone")
        time.sleep(every)
    return got


def begin(number):
    starts[number] = dict(start=number, begin_ns=time.time_ns(), kill_pid=None, sent_ns=None, exit_before_kill=None)
    if (started := ctl("start")).returncode:
        raise Incomplete(f"the server didn't start: {started.stdout[-1500:]}")
    starts[number].update(up_ns=time.time_ns(), reply=started.stdout.strip(), pid=pid())


def exit_code():
    try:
        return int(exit_file.read_text().strip())
    except (FileNotFoundError, ValueError):
        return None


def kill_server(number, server):
    row = starts[number]
    row.update(kill_pid=server, exit_before_kill=exit_code())
    if row["exit_before_kill"] is not None:
        return
    row["signal_ns"] = time.time_ns()
    try:
        os.kill(server, signal.SIGKILL)
        row["sent_ns"] = time.time_ns()
    except ProcessLookupError:
        row["gone_before_signal"] = True
    time.sleep(1)


def end(number, kill):
    row = starts[number]
    if kill and not row["kill_pid"] and (p := pid()):
        kill_server(number, p)
    row.update(exit_before_stop=exit_code(), stop_ns=time.time_ns())
    stopped = ctl("stop")  # also the Wine processes a killed server leaves
    row.update(stopped_ns=time.time_ns(), stop_rc=stopped.returncode, stop_reply=stopped.stdout.strip(),
               exit=exit_code(), exit_ns=exit_file.stat().st_mtime_ns if exit_file.exists() else None, revision=revision())
    with (out / "server-exits.jsonl").open("a") as stream:
        print(json.dumps(row), file=stream)
    say("INFO server exit", json.dumps(row))
    server_log = lab / "logs/enshrouded_server.log"
    if server_log.exists():
        shutil.copy(server_log, out / f"server-start{number}.log")
    if klog.exists():
        shutil.move(klog, out / f"kiln-start{number}.log")
    if world.exists():
        shutil.copy(world, out / f"world-after-{number}.ksd")
    seen = kiln / "data" / RULES
    for name in ("pieces.json", "uses.txt"):
        if (seen / name).exists():
            shutil.move(seen / name, out / f"{number}-{name}")


def run(number, kill=True):
    say(f"== start {number}")
    data.mkdir(parents=True, exist_ok=True)
    (data / "task.json").write_text(json.dumps({"start": number, "do": STARTS[number]}))
    answer, dying = data / f"told-{number}.json", data / f"dying-{number}"
    begin(number)
    if number in DIES:
        server = starts[number]["pid"] or until("the server's process", 60, pid)
        until("the save", 200, lambda: dying.exists() or (answer.exists() and "error" in json.loads(answer.read_text())), every=0.002,
              alive=lambda: Path(f"/proc/{server}").exists())
        starts[number].update(marker_ns=dying.stat().st_mtime_ns if dying.exists() else None, delay_s=DIES[number])
        time.sleep(DIES[number])
        kill_server(number, server)
    else:
        until("the mod's answer", 420, answer.exists)
    shutil.copy(answer, out / answer.name)
    end(number, kill)
    told[number] = json.loads(answer.read_text())
    if "error" in told[number]:
        raise Incomplete(f"start {number}: {told[number]['error'][:1500]}")
    say(f"INFO start {number}: the world on disk is revision {revision()}, the mod's save was {told[number].get('save')}")


def without_kiln(number):
    say(f"== start {number}")
    before = revision()
    proxy.rename(aside / "dinput8.dll")
    try:
        begin(number)
        until("the game writes the world by itself", 240, lambda: revision() not in (None, before))
        end(number, kill=False)
    finally:
        (aside / "dinput8.dll").rename(proxy)
    if (out / f"kiln-start{number}.log").exists():
        raise Incomplete("Kiln ran in a start that was meant to be without it")
    say(f"INFO the game alone took the world from revision {before} to {revision()}")


def rules(there):
    here, away = kiln / "mods" / RULES, aside / RULES
    if there and away.exists():
        away.rename(here)
    if not there and here.exists():
        here.rename(away)


def last_release():
    """The files of the last released Kiln in place of this one's; what a server keeps (mods, data, settings) stays. Returns the way back."""
    step = tomllib.loads(Path("pipeline/checks/last-release.toml").read_text())["step"]["fetch-last-server"]
    pack = aside / "last.zip"
    url = step["run"].split()[-1]
    with urllib.request.urlopen(urllib.request.Request(url, headers={"User-Agent": "kiln-build"}), timeout=120) as got, pack.open("wb") as f:
        shutil.copyfileobj(got, f)
    if hashlib.sha256(pack.read_bytes()).hexdigest() != step["sha256"]:
        raise Incomplete("the last release's package isn't the one its checksum names")
    this = aside / "this"
    this.mkdir()
    with zipfile.ZipFile(pack) as z:
        parts = {"/".join(n.split("/")[:2]) for n in z.namelist() if n.startswith("kiln/")} - {"kiln/mods", "kiln/kiln.json", "kiln/"} | {"dinput8.dll"}
        moved = [p for p in sorted(parts) if (lab / p).exists()]
        for p in moved:
            (this / p).parent.mkdir(exist_ok=True)
            (lab / p).rename(this / p)
        z.extractall(lab, [n for n in z.namelist() if n == "dinput8.dll" or "/".join(n.split("/")[:2]) in parts])
    say("INFO", url.rsplit("/", 1)[-1])

    def back():
        for p in parts:
            shutil.rmtree(lab / p) if (lab / p).is_dir() else (lab / p).unlink(missing_ok=True)
        for p in moved:
            (this / p).rename(lab / p)
    return back


# ---- what must hold --------------------------------------------------------------------------------------------------------

def stacks(look, name):
    return [(*s[:5], s[5] & ~IS_NEW, *s[6:]) for piece in look[name] for s in piece["stacks"]]


def differs(want, got, names):
    """What the second look has not as the first, in words; empty: every stack is where it was, and every piece there once."""
    wrong = []
    for name in names:
        if len(got[name]) != 1:
            wrong.append(f"{name} is there {len(got[name])} times")
            continue
        had, has = stacks(want, name), stacks(got, name)
        if had != has:
            lost, new = sorted(set(had) - set(has), key=str), sorted(set(has) - set(had), key=str)
            wrong.append(f"{name}: {len(has)} of {len(had)} stacks; missing {lost[:3]}, new {new[:3]}")
        if want[name] and want[name][0]["used_item"] != got[name][0]["used_item"]:
            wrong.append(f"{name}: placed with {got[name][0]['used_item']}")
    return wrong


def same(want, got, what, names=tuple(PIECES)):
    wrong = differs(want, got, names)
    check(not wrong, f"{what}: {sum(len(stacks(got, n)) for n in names)} stacks, each where it was" + (f"; {'; '.join(wrong)}" if wrong else ""))


def opens(look, name):
    """The game offers a chest while a player is in the world, so its own chest beside the pieces says whether there is a prompt now."""
    return bool(look[name]) and look[name][0]["prompt"] == (name == "tub" or look["plain"][0]["prompt"])


def themselves(look, what):
    for name, item in PIECES.items():
        piece = look[name][0] if look[name] else {}
        kind = piece.get("template")
        check(name == "plain" or (kind == look_of[name] and piece.get("slots") == SLOTS.get(name) and opens(look, name)),
              f"{what}, {name}: {kind}, {piece.get('slots')} slots, title {piece.get('title')!r}, prompt {piece.get('prompt')}")
    check(look["named"][0]["title"] == "Supplies", f"{what}: a player's name stays ({look['named'][0]['title']!r})")


look_of = {}


def judge():
    first = told[1]["look b"]
    for name in PIECES:
        look_of[name] = first[name][0]["template"] if first[name] else None
    for name, n in {"full": 48, "one": 1, "empty": 0, "named": 0, "shelf": 8, "big": 120, "plain": 24}.items():
        if len(stacks(first, name)) != n:
            raise Incomplete(f"start 1: {name} holds {len(stacks(first, name))} stacks, not {n}")
    if stacks(first, "one")[0][0] != 47:
        raise Incomplete("the one stack is not in the last slot")
    themselves(first, "start 1")
    for number, before in ((2, 1), (3, 2)):
        same(told[before]["look b"], told[number]["look a"], f"start {number}, with the mod")
        themselves(told[number]["look a"], f"start {number}")
    a, b = told[2]["look b"], told[3]["look b"]
    check((len(stacks(a, "one")), len(stacks(a, "empty")), len(stacks(b, "one")), len(stacks(b, "empty"))) == (0, 5, 3, 0), "one was emptied and filled again, another filled and emptied")

    last = told[3]["look b"]
    for number, how in ((4, "Kiln without the mod"), (6, "the last released Kiln, after the game alone")):
        got = told[number]["look a"]
        same(last, got, f"start {number}, {how}")
        same(last, told[number]["look b"], f"start {number}, after its save")
        for name in ("full", "one", "shelf", "big", "named"):
            check(got[name] and got[name][0]["template"] != look_of[name] and opens(got, name), f"start {number}, {name}: {got[name][0]['template']}, {got[name][0]['slots']} slots, title {got[name][0]['title']!r}" if got[name] else f"start {number}, {name}: gone")
        check(got["named"] and got["named"][0]["title"] == "Supplies", f"start {number}: a player's name stays")
        for name in ("empty", "tub"):
            check(got[name] and got[name][0]["template"] == look_of[name], f"start {number}, {name}: as the game has it")

    t = told[4]
    check(t["use full"]["offered"] and t["use full"]["accepted"], f"without the mod a player opens the box: {t['use full']}")
    check(t["carry full"]["taken"] and t["carry full"]["back"], f"... takes a stack out and puts it back: {t['carry full']}")
    t = told[7]
    same(last, t["look a"], "start 7, with the mod again")
    themselves(t["look a"], "start 7")
    check(t["use full"]["offered"] and t["use full"]["accepted"], f"a player opens the cabinet: {t['use full']}")
    check(t["use tub"]["offered"] and t["use tub"]["accepted"] and t["use tub"]["moved"] > 0.5, f"a player sits down in the bath: {t['use tub']}")
    check(t["carry full"]["taken"] and t["carry full"]["carried"] == t["carry full"]["count"] and t["carry full"]["back"], f"a player takes a stack out and puts it back: {t['carry full']}")
    same(last, t["look b"], "after the player")
    check(t["look b"]["plain"][0]["prompt"], "with a player there the game offers its own chest")
    themselves(t["look b"], "start 7, with a player there")
    same(last, t["look c"], "after a copy was made")
    check(t["copy full"]["props"] >= 1 and len(t["look c"]["full-copy"]) == 1 and not stacks(t["look c"], "full-copy"), f"the copy is there once and empty: {t['copy full']}")
    r = t["remove shelf"]
    check(r["kept"] == "HoldsItems" and r["filled"] == 8 and r["gone"] and r["left"] == 0, f"Kiln says that the shelf is full before it goes: {r}")
    same(last, t["look d"], f"after the shelf was removed and undone ({t['undo shelf']})")
    same(t["look d"], t["look e"], "after the save")

    before = [t["look e"]]
    for number in (8, 9, 10, 11):
        got = told[number]["look a"]
        ways = [differs(want, got, tuple(PIECES)) for want in before]
        which = next((i for i, wrong in enumerate(ways) if not wrong), None)
        check(which is not None, f"start {number}: the world as it was {('before the change', 'after it')[which] if which is not None and len(before) > 1 else 'saved'}"
              if which is not None else f"start {number}: neither before nor after the change: {ways}")
        before = [got, told[number]["look b"]]
    same(told[11]["look a"], told[11]["look b"], "start 11, after its save")
    themselves(told[11]["look b"], "at the end")


def main():
    aside.mkdir()
    run(1)
    run(2, kill=False)
    run(3)
    rules(False)
    run(4)
    without_kiln(5)
    back = last_release()
    try:
        run(6)
    finally:
        back()
    rules(True)
    for number in (7, 8, 9, 10, 11):
        run(number)


whole = True
try:
    if JUDGE:
        told.update({n: json.loads((JUDGE / f"told-{n}.json").read_text()) for n in STARTS if (JUDGE / f"told-{n}.json").exists()})
    else:
        main()
except Incomplete as e:
    whole = say("INFO", e)
finally:
    if not JUDGE:
        pending = next((n for n, row in starts.items() if "stopped_ns" not in row), None)
        if pending is not None:
            end(pending, kill=False)  # keep early exits, even when the answer never came
        else:
            ctl("stop")
try:
    judge()  # also what there is of a lab that stopped early
except (Incomplete, KeyError) as e:
    whole = say("INFO no further:", type(e).__name__, e)
code, word = (1, "failed") if results["FAIL"] else (0, "passed") if whole and results["PASS"] else (3, "incomplete")
say(f"RESULT {word}: {results['PASS']} passed, {results['FAIL']} failed")
sys.exit(code)
