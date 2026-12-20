#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Does the water simulation's set of failed wakes pass 100 after a SceneChunk reset, and stay there?

docs/re/world.md "Waking a sleeping chunk, and the 100-chunk ceiling". Run by tools/run lab with the mods labbot-test and
water-wake-test. Founds bases on open ground, makes a wet pit in every 8 m water chunk of them, sends the only player far
away until the game resets those scenes, brings them back, and follows the counts with kiln.build's lab debug channel
(waterstore, waterwatch). Prints one RESULT line; exits 0 when the question is answered, 3 when fewer than --need chunks
got wet, 1 on a broken run. --expect stuck|freed makes the answer a check.
"""
import argparse
import json
import os
import re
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
a = ap.parse_args()

lab, name = os.environ["KILN_LAB_DIR"], os.environ["KILN_LAB_NAME"]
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
        raise SystemExit(f"ww {line}: {json.dumps(rep)}")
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
ww("level")
say(f"{pits} wet pits in bases")
if pits < a.need:
    say(f"RESULT not reached: {pits} wet chunks, {a.need} needed")
    sys.exit(3)

if a.reset != 1800:
    ww(f"reset {a.reset}")
start = size()
debug(f"waterwatch {int(min(7200, a.reset + 400))}")
go(*a.far)
left = time.time()
seen = None
while time.time() - left < a.reset + 300:
    time.sleep(2)
    c = counts(quiet=True)
    if seen is None and (c["reloading"] > 0 or c["failed"] > 0):
        seen = time.time() - left
        say(f"reset seen {seen:.0f} s after leaving")
    if seen is not None and time.time() - left > seen + 45:
        break
away = counts()
back_at = time.time()
go(a.at[0] + a.step * (a.grid[0] - 1) / 2, a.at[1] + a.step * (a.grid[1] - 1) / 2)
rows = []
while time.time() - back_at < a.after:
    rows.append(counts(quiet=True))
    time.sleep(5)
say("after the return", json.dumps([[r["flowing"], r["sleeping"], r["requests"], r["failed"], r["reloading"]] for r in rows]))
ww("level")
ww("pour 2", wait=180, must=False)
end = counts()
ww("level")
for ln in since(start):
    if "water watch" in ln:
        out.write(ln + "\n")
peak = max([int(m.group(1)) for ln in since(start) for m in [re.search(r"failed wakes (\d+)", ln)] if m] + [away["failed"]])
answer = "no reset seen" if seen is None else "stuck" if end["failed"] > 100 else "freed" if peak > 100 else "never over 100"
say("RESULT", answer, json.dumps({"pits": pits, "reset_s": a.reset, "seen_after_s": seen and round(seen), "peak_failed": peak,
                                  "mode": end["mode"], "before": before, "away": away, "end": end}))
bot.leave()
if seen is None or (a.expect and answer != a.expect):
    sys.exit(1)
