#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
# The line-zone lab's bots: three lab bots join ("Zone Caster", "Zone High", "Zone Low"); each "zone-line-test: MOVE <name> x y z"
# line in kiln.log moves that bot there; it ends when the mod prints "zone-line-test: done" (exit 0 with no FAIL line, 1 with one).
# tools/run lab gives KILN_LAB_DIR (the lab folder) and KILN_LAB_PORT (its labPort); it runs from the checkout's root.
import os
import re
import sys
import time

sys.path.insert(0, os.path.join(os.getcwd(), "tools", "labbot"))
import labbot  # noqa: E402

log = os.path.join(os.environ["KILN_LAB_DIR"], "kiln", "logs", "kiln.log")
lab = labbot.Lab(int(os.environ["KILN_LAB_PORT"]))
names = ["Zone Caster", "Zone High", "Zone Low"]
bots = {}
for n in names:
    bots[n] = lab.spawn(n)
    print("bot", n, bots[n].info(), flush=True)
move = re.compile(r"zone-line-test: MOVE (Zone \w+) (-?[0-9.]+) (-?[0-9.]+) (-?[0-9.]+)")
deadline = time.time() + float(os.environ.get("DRIVE_SECONDS", "1500"))
done, failed, seen = False, False, 0
while time.time() < deadline and not done:
    bots["Zone Caster"].stay(1)
    try:
        with open(log, errors="replace") as f:
            lines = f.read().splitlines()
    except OSError:
        continue
    for line in lines[seen:]:
        m = move.search(line)
        if m:
            at = bots[m.group(1)].move_to(float(m.group(2)), float(m.group(3)), float(m.group(4)))
            print("moved", m.group(1), "to", m.group(2), m.group(3), m.group(4), "now", at, flush=True)
        if "zone-line-test: " in line and (" PASS " in line or " FAIL " in line or " INFO " in line):
            print(line, flush=True)
        failed |= "zone-line-test: FAIL" in line
        done |= "zone-line-test: done" in line
    seen = len(lines)
print("DONE" if done else "TIMEOUT", flush=True)
for b in bots.values():
    try:
        b.leave()
    except labbot.LabBotError:
        pass
sys.exit(0 if done and not failed else 1)
