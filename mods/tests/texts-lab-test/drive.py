#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
# The block texts lab's driver (0.2.0-dev.33.23, api-texts-blocks review). One lab bot joins; it runs /textslab (texts-lab-test)
# while lab peers stand in for its player (labbot-test's standin op, Network.LabStandIn), each with its own handshake: no
# language, "fr-FR", "de_DE", "fr_CA", a 200-letter value and one with markup. Each answer must carry the language the server
# reads for the bot's player (Players.LanguageOf) and the status's and spell's names in it. Then it waits for
# "texts-lab-test: done" (the mod's own reads) and exits 0 when no check failed.
# tools/run lab gives KILN_LAB_DIR (the lab folder) and KILN_LAB_PORT (its labPort); it runs from the checkout's root:
#   tools/run lab <wt> --name texts-lab --build --mod mods/tests/labbot-test --mod mods/tests/texts-lab-test --out <out> \
#     -- python3 -I mods/tests/texts-lab-test/drive.py
# Passing: exit 0 and "DRIVER SUMMARY 9 passed, 0 failed" (done + 8 answers), the mod's "SUMMARY 20 passed, 0 failed" (33.24:
# 4 of them read the spell's texts before the world runs, one right after Spells.Define in OnLoad).
import os
import sys
import time

sys.path.insert(0, os.path.join(os.getcwd(), "tools", "labbot"))
import labbot  # noqa: E402

port = int(os.environ["KILN_LAB_PORT"])
log = os.path.join(os.environ["KILN_LAB_DIR"], "kiln", "logs", "kiln.log")
passed, failed = 0, 0


def check(ok, what):
    global passed, failed
    if ok:
        passed += 1
    else:
        failed += 1
    print(("PASS " if ok else "FAIL ") + what, flush=True)


def mod_done(seconds):
    end = time.time() + seconds
    while time.time() < end:
        try:
            with open(log, errors="replace") as f:
                text = f.read()
            if "texts-lab-test: done" in text:
                return text
        except OSError:
            pass
        bot.stay(2)
    return None


lab = labbot.Lab(port)
bot = lab.spawn("Texts Bot")
print("bot", bot.info(), flush=True)

# the mod's own reads first: the names are in the game's tables once it says done
text = mod_done(float(os.environ.get("DRIVE_SECONDS", "600")))
check(text is not None, "texts-lab-test said done")
for line in (text or "").splitlines():
    if "texts-lab-test: " in line and any(k in line for k in (" PASS ", " FAIL ", " INFO ", " SUMMARY ")):
        print("  mod:", line.split("texts-lab-test: ", 1)[1], flush=True)
        if "texts-lab-test: FAIL" in line:
            failed += 1


def ask(label, want):
    rep = bot.command("textslab")
    output = [str(x) for x in (rep.get("output") or [])]
    try:
        told = bot.wait_told("textslab lang=", timeout=20)["text"]
    except labbot.LabBotError as e:
        told = f"(nothing: {e})"
    print(f"  {label}: done {rep.get('done')!r} output {output!r}; told {told!r}", flush=True)
    check(any(o.endswith(want) for o in output) or told.endswith(want), f"{label}: the answer is '{want}'")


# a lab bot's own game speaks no Kiln: no language
ask("no stand-in (a game without Kiln)", "textslab lang=none status=Frost Ward spell=Frost Shard")

cases = [
    ("fr-FR", "textslab lang=fr-fr status=Garde de givre spell=Éclat de givre"),
    ("de_DE", "textslab lang=de-de status=Frostschutz spell=Frostsplitter"),
    ("fr_CA", "textslab lang=fr-ca status=Garde de givre spell=Éclat de givre"),
    ("x" * 200, "textslab lang=none status=Frost Ward spell=Frost Shard"),
    ("<b>fr</b>", "textslab lang=none status=Frost Ward spell=Frost Shard"),
]
for i, (language, want) in enumerate(cases):
    game = labbot.Lab(port, name=f"texts-game-{i}", props={"kiln.language": language})
    try:
        game.stand_in(bot)
        shown = language if len(language) <= 20 else f"{language[:6]}...({len(language)} letters)"
        ask(f"stand-in with kiln.language {shown!r}", want)
        game.stand_down()
    finally:
        game.close()

# the stand-ins are gone: the bot's player has no language again
ask("after the stand-ins", "textslab lang=none status=Frost Ward spell=Frost Shard")

bot.leave()
print(f"DRIVER SUMMARY {passed} passed, {failed} failed", flush=True)
sys.exit(0 if failed == 0 else 1)
