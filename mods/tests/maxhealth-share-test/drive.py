#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
# The max-health share lab's bot (tools/run lab ... -- python3 -I mods/tests/maxhealth-share-test/drive.py): one lab bot joins
# (maxhealth-share-test works next to it and uses it as the caster) and stays until the mod prints "maxhealth-share-test: done"
# in kiln.log. KILN_LAB_DIR (the lab folder) and KILN_LAB_PORT (its labPort) come from the lab engine; run from the worktree.
import os
import sys
import time

sys.path.insert(0, os.path.join(os.getcwd(), "tools", "labbot"))
import labbot  # noqa: E402

log = os.path.join(os.environ["KILN_LAB_DIR"], "kiln", "logs", "kiln.log")
lab = labbot.Lab(int(os.environ["KILN_LAB_PORT"]))
bot = lab.spawn("Share Bot")
print("bot", bot.info(), flush=True)
deadline = time.time() + float(os.environ.get("DRIVE_SECONDS", "1100"))
done = False
while time.time() < deadline and not done:
    bot.stay(15)
    try:
        with open(log, errors="replace") as f:
            done = "maxhealth-share-test: done" in f.read()
    except OSError:
        pass
print("DONE" if done else "TIMEOUT", flush=True)
bot.leave()
sys.exit(0 if done else 3)
