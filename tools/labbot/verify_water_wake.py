#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Does the water simulation's set of failed wakes pass 100 after a SceneChunk reset, and stay there?

docs/re/world.md "Waking a sleeping chunk, and the 100-chunk ceiling". Run by tools/run lab with the mods labbot-test and
water-wake-test. Founds bases on open ground, makes a wet pit in every 8 m water chunk of them, sends the only player far
away until the game resets those scenes, follows the counts with kiln.build's lab debug channel (waterstore, waterwatch),
then brings them back (not with --stay-away), reads every pit's water and pours into each: a chunk that stays asleep refuses.
Prints one RESULT line; exits 0 when the question is answered, 3 when fewer than --need chunks got wet, 1 on a broken run.
--expect stuck|freed makes the answer a check. pits-*.json in the output hold each pit's water and answer, so two runs can be
compared pit by pit (--compare A B, no lab needed): the pits that still took water in A must hold the same water in B.
It restarts the lab server (the debug channel is read at start), which a win1 lab cannot do from a driver: run it on hz1 or
the PC (tools/run lab ... --need wine).
"""
import argparse
import json
import os
import re
import shutil
import subprocess
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import labbot  # noqa: E402

ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
ap.add_argument("--at", type=float, nargs=2, default=(3800, 1434), help="the first base's x z")
ap.add_argument("--grid", type=int, nargs=2, default=(4, 2), help="bases along x and z")
ap.add_argument("--step", type=float, default=45, help="metres between bases")
ap.add_argument("--far", type=float, nargs=2, default=(3024, 1550), help="where the player waits")
ap.add_argument("--reset", type=float, default=60, help="seconds until a left scene resets; 1800: the game's own time")
ap.add_argument("--after", type=float, default=90, help="seconds to watch after the return")
ap.add_argument("--need", type=int, default=110, help="wet chunks needed to ask the question")
ap.add_argument("--ballast", type=int, default=0, help="MiB of water heap to take first (waterballast)")
ap.add_argument("--expect", choices=("stuck", "freed"))
ap.add_argument("--away", type=float, default=60, help="seconds to watch after the reset before the return")
ap.add_argument("--stay-away", action="store_true", help="the player never returns: watch --after seconds more, no pit checks")
ap.add_argument("--cap", type=int, default=0, help="waterStoreMaxMiB for this lab (with --ballast: the game's own 90%% trim)")
ap.add_argument("--compare", nargs=2, metavar=("A", "B"), help="compare two runs' output folders and exit")
a = ap.parse_args()


def compare(one, two):
    load = lambda d, n: json.load(open(os.path.join(d, f"pits-{n}.json")))
    took = [p for p, r in load(one, "pour").items() if r == "ok"]
    asleep = [p for p, r in load(one, "pour").items() if r != "ok"]
    other = load(two, "pour")
    print(f"A: {len(took)} pits took water, {len(asleep)} did not; B: {sum(r == 'ok' for r in other.values())} of {len(other)} took water")
    for what in ("before", "back", "poured"):
        x, y = load(one, what), load(two, what)
        gap = sorted(((abs(x[p] - y[p]), p, x[p], y[p]) for p in took if x.get(p) is not None and y.get(p) is not None), reverse=True)
        total = lambda d: sum(d[p] or 0 for p in took)
        print(f"{what:7s} the pits never asleep in A: {total(x):9.2f} cells in A, {total(y):9.2f} in B; largest gap in one pit "
              f"{gap[0][0]:.3f} cells ({gap[0][1]}: {gap[0][2]:.3f} / {gap[0][3]:.3f}); over 1 cell: {sum(g[0] > 1 for g in gap)} of {len(gap)}")


if a.compare:
    compare(*a.compare)
    sys.exit(0)

lab, name = os.environ["KILN_LAB_DIR"], os.environ["KILN_LAB_NAME"]
if not os.environ.get("KILN_LAB_CTL") and os.name == "nt":
    raise SystemExit("verify_water_wake.py restarts the lab server, and a win1 lab gives its driver no way to: run it on hz1 "
                     "or the PC (tools/run lab ... --need wine)")
dbg, klog = os.path.join(lab, "kiln/data/kiln.build"), os.path.join(lab, "kiln/logs/kiln.log")
out = open(os.path.join(os.environ.get("KILN_LAB_OUT", "."), "driver.log"), "a", buffering=1)
COUNTS = re.compile(r"mode (-?\d+), flowing (-?\d+), sleeping (-?\d+), wake requests (-?\d+), failed wakes (-?\d+).*reloading (-?\d+)")


def say(*parts):
    line = time.strftime("%H:%M:%S ") + " ".join(str(p) for p in parts)
    print(line, flush=True)
    out.write(line + "\n")


def size():
    try:
        return os.path.getsize(klog)
    except OSError:
        return 0


def since(start):
    with open(klog, "rb") as f:
        f.seek(start)
        return f.read().decode("utf-8", "replace").replace("\r", "").splitlines()


def restart():
    os.makedirs(dbg, exist_ok=True)
    open(os.path.join(dbg, "debug"), "w").close()
    if a.cap:
        with open(os.path.join(lab, "kiln/config/build.json"), "w") as f:
            json.dump({"waterStoreMaxMiB": a.cap}, f)
    ctl = os.environ.get("KILN_LAB_CTL")
    for step in ([[ctl, "restart"]] if ctl else [["tools/lab/lab.sh", "stop", name], ["tools/lab/lab.sh", "start", name]]):
        subprocess.run(step, check=True, stdin=subprocess.DEVNULL)


def debug(line, wait=30):
    cmd, start, end = os.path.join(dbg, "cmd"), size(), time.time() + wait
    with open(cmd + ".tmp", "w") as f:
        f.write(line + "\n")
    os.replace(cmd + ".tmp", cmd)
    while os.path.exists(cmd):
        if time.time() > end:
            raise SystemExit(f"kiln.build never took '{line}': is the debug channel on?")
        time.sleep(0.1)
    time.sleep(0.5)
    return [ln for ln in since(start) if "build debug" in ln]


def counts(quiet=False):
    for ln in debug("waterstore"):
        m = COUNTS.search(ln)
        if m:
            got = dict(zip(("mode", "flowing", "sleeping", "requests", "failed", "reloading"), map(int, m.groups())))
            if not quiet:
                say("counts", json.dumps(got))
            return got
    raise SystemExit("waterstore gave no water chunk line")


def ww(line, wait=60, must=True):
    start, what, end = size(), line.split()[0], time.time() + wait
    rep = bot.command("ww " + line)
    if rep.get("denied") or not rep.get("found", True) or rep.get("error"):
        if must:
            raise SystemExit(f"ww {line}: {json.dumps(rep)}")
        say(f"ww {line}:", json.dumps(rep))
        return None
    while time.time() < end:
        for ln in since(start):
            m = re.search(rf"water-wake-test: (DONE|FAIL) {what} ?(.*)", ln)
            if m:
                say(f"ww {line}:", m.group(1), m.group(2))
                if must and m.group(1) == "FAIL":
                    raise SystemExit(1)
                return m.group(2) if m.group(1) == "DONE" else None
        time.sleep(0.2)
    raise SystemExit(f"ww {line}: no answer in {wait} s")


def go(x, z):
    y = float(re.search(r" y=(\S+)", " " + ww(f"ground {x} {z}")).group(1))
    say("player at", bot.move_to(x, y + 1, z))


restart()
for _ in range(60):
    try:
        lb = labbot.Lab(int(os.environ["KILN_LAB_PORT"]))
        break
    except (labbot.LabBotError, OSError):
        time.sleep(1)
else:
    raise SystemExit("no lab channel after the restart")
bot = lb.spawn("Water Alder")
bot.ready()
time.sleep(3)
counts()
if a.ballast:
    for ln in debug(f"waterballast {a.ballast} 1024", wait=120):
        say(ln)

pits = 0
for i in range(a.grid[0]):
    for k in range(a.grid[1]):
        x, z = a.at[0] + i * a.step, a.at[1] + k * a.step
        go(x, z)
        if ww(f"base {x} {z}", must=False) is None:
            continue
        time.sleep(2)
        m = re.search(r"pits (\d+)", ww("pits", wait=300))
        pits = int(m.group(1))
before = counts()
ww("level before", must=False)
say(f"{pits} wet pits in bases")
if pits < a.need:
    say(f"RESULT not reached: {pits} wet chunks, {a.need} needed")
    sys.exit(3)

STEP = re.compile(r"^\[. (\d+):(\d+):([\d.]+)\].*water watch step (\d+): .*wake requests (-?\d+), failed wakes (-?\d+)")
start = size()


def watched():
    """(seconds of the day, step, requests, failed) of every waterwatch line since the player left."""
    return [(int(m[1]) * 3600 + int(m[2]) * 60 + float(m[3]), int(m[4]), int(m[5]), int(m[6]))
            for m in map(STEP.match, since(start)) if m]


def keep(*names):
    for n in names:
        pit_file = os.path.join(lab, f"kiln/data/water-wake-test/pits-{n}.json")
        if os.path.exists(pit_file):
            shutil.copy(pit_file, os.environ.get("KILN_LAB_OUT", "."))
        else:
            say(f"no {pit_file}")


if a.reset != 1800:
    ww(f"reset {a.reset}")
debug(f"waterwatch {int(min(7200, a.reset + 900 + a.away + a.after))}")
go(*a.far)
left = time.time()
seen = None
while seen is None and time.time() - left < a.reset + 600:
    time.sleep(2)
    # One chunk's wake fails now and then; the bases' reset asks for all of them at once.
    if any(requests >= 50 for _, _, requests, _ in watched()):
        seen = time.time() - left
        say(f"reset seen {seen:.0f} s after leaving")
rows = []
for _ in range(int(a.away // 5)):
    time.sleep(5)
    rows.append(counts(quiet=True))
away = counts()


def short(rows):
    return json.dumps([[r["flowing"], r["sleeping"], r["requests"], r["failed"], r["reloading"]] for r in rows])


say("player away [flowing, sleeping, requests, failed, reloading]", short(rows))
rows = []
back_at = time.time()
if not a.stay_away:
    go(a.at[0] + a.step * (a.grid[0] - 1) / 2, a.at[1] + a.step * (a.grid[1] - 1) / 2)
while time.time() - back_at < a.after:
    time.sleep(5)
    rows.append(counts(quiet=True))
say("player still away" if a.stay_away else "player back", short(rows))
poured = None
if not a.stay_away:
    ww("level back", must=False)
    poured = ww("pour 2", wait=300, must=False)
    time.sleep(5)
    ww("level poured", must=False)
    keep("before", "back", "pour", "poured")
end = counts()
debug("waterstore")
steps = watched()
with open(os.path.join(os.environ.get("KILN_LAB_OUT", "."), "watch.json"), "w") as f:
    json.dump(steps, f)
peak = max((failed for _, _, _, failed in steps), default=0)
burst = [s for s in steps if s[2] >= 50]
drained = next((s for s in steps if burst and s[1] > burst[0][1] and s[2] <= 1), None)
answer = "no reset seen" if seen is None else "stuck" if end["failed"] > 100 else "freed" if peak > 100 else "never over 100"
say("RESULT", answer, json.dumps({
    "pits": pits, "reset_s": a.reset, "seen_after_s": seen and round(seen), "peak_failed": peak,
    "asked_to_wake": max((s[2] for s in steps), default=0), "all_awake_after_s": drained and round(drained[0] - burst[0][0], 2),
    "mode": end["mode"], "poured": poured, "stayed_away": a.stay_away, "before": before, "away": away, "end": end}))
bot.leave()
if seen is None or (a.expect and answer != a.expect):
    sys.exit(1)
