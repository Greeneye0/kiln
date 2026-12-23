#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The game's test whether a falling player's head is in rock (docs/re/rider-recovery.md, "Stock emergency return") on
every measured executable.

python3 -I native/services/world/tests/rider_rock_check_sigdb_test.py

The feature resolves from the executable's own bytes, its pattern is found exactly once, and the test has exactly one
direct caller: it asks only for a player whose locomotion state is Falling, passes its program context on, and starts the
emergency routine when the answer is yes. That routine has a second caller, the countdown for leaving the playable area,
which does not come through the test. It reads files only; nothing is launched or written. Without any game executable it
is skipped; with them, every listed build must be there.
"""
import re
import struct
import sys
import unittest
from pathlib import Path

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools" / "sigport"))
from peimg import Image  # noqa: E402
from sides import merged  # noqa: E402
from sigdb_check import Resolver  # noqa: E402

BIN = Path("/mnt/Dongus/kiln-wave/sfi/out/binaries")
BUILDS = ("server-26430253", "server-27054986", "server-27094742", "server-27235125", "server-27410843",
          "client-26430625", "client-27054636", "client-27063612", "client-27093864", "client-27234833",
          "client-27410447")
FEATURE, CHECK = "world.rider_rock_check", "world/InsideVoxelCollision"
# cmp byte [locomotion + 0x59], 2 (Falling); jne; cmp qword [no Teleport], 0; jne; r9 = the voxel grid; rcx = r13, the
# program context; r8 = the transform; call the test
ASKS = re.compile(rb"\x80.\x59\x02\x75.\x48\x83\x7d.\x00\x75.\x4c\x8b\x8d.{4}\x49\x8b\xcd\x4c\x8b\x45.\Z", re.S)
# test al, al; je past the call; lea rcx, [the routine's row]; call the emergency routine
ANSWER = re.compile(rb"\x84\xc0\x74(.)(?:\x48\x8d\x4d.|\x48\x8d\x4c\x24.)\xe8(.{4})", re.S)


def needed(doc):
    """The definitions the feature needs, with the symbols that capture its constants and the scopes they use."""
    feature = doc["features"][FEATURE]
    pending = list(feature["symbols"])
    pending += [n for n, d in doc["symbols"].items()
                if any("{" + c + ":" in f.get("pattern", "") for f in d.get("find", []) for c in feature["constants"])]
    symbols = {}
    while pending:
        name = pending.pop()
        if name in symbols or name not in doc["symbols"]:
            continue
        symbols[name] = doc["symbols"][name]
        pending += [f["scope"]["symbol"] for f in symbols[name]["find"] if "scope" in f]
    return {"symbols": symbols, "constants": {c: doc["constants"][c] for c in feature["constants"] if c in doc["constants"]},
            "features": {FEATURE: feature}}


def callers(code, start, target):
    """RVAs of the direct calls of and jumps to `target`."""
    out = []
    for op in (b"\xe8", b"\xe9"):
        at = code.find(op)
        while 0 <= at <= len(code) - 5:
            if start + at + 5 + struct.unpack_from("<i", code, at + 1)[0] == target:
                out.append(start + at)
            at = code.find(op, at + 1)
    return out


class RiderRockCheckSigdb(unittest.TestCase):
    def test_every_build(self):
        seen = 0
        for build in BUILDS:
            side = build.split("-")[0]
            exe = BIN / build / ("enshrouded_server.exe" if side == "server" else "enshrouded.exe")
            if not exe.is_file():
                continue
            seen += 1
            with self.subTest(build=build):
                image = Image(exe)
                symbols, constants, features = Resolver(image, needed(merged(ROOT / f"sigdb/symbols/{side}.json"))).run()
                self.assertTrue(features.get(FEATURE), f"{build}: " + str(
                    {n: r for n, r in {**symbols, **constants}.items() if not r.get("ok")}))
                start, size = image.sections[".text"]
                code = bytes(image.img[start:start + size])
                calls = callers(code, start, symbols[CHECK]["rva"])
                self.assertEqual(1, len(calls), "one caller")
                call = calls[0] - start
                self.assertRegex(code[call - 28:call], ASKS)
                answer = ANSWER.match(code, call + 5)
                self.assertTrue(answer, "a yes goes straight to the emergency routine")
                self.assertEqual(answer.end(), call + 5 + 4 + answer[1][0], "a no goes past it")
                routine = start + answer.end() + struct.unpack("<i", answer[2])[0]
                self.assertEqual(2, len(callers(code, start, routine)), "the playable area's countdown is the other way in")
        if not seen:
            self.skipTest("no game executables on this machine")
        self.assertEqual(len(BUILDS), seen, "every listed build was read")


if __name__ == "__main__":
    unittest.main()
