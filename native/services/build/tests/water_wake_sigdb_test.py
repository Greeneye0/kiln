#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Read-only sigdb qualification of build.water_wake_retry (build/WaterMaintenance) across the pinned binaries.

kiln.build's Before-hook on the water simulation's maintenance step empties its set of failed wakes when it is over the
retry array's size (water_wake.h; docs/re/world.md "Waking a sleeping chunk, and the 100-chunk ceiling"), and its lab debug
channel reads the counts. This checks, per exe: the step and the scene reset request match exactly once, the feature needs
exactly what the hook uses, every offset resolves to the known value, the set's fields are the ones the game's own insert
uses, the step is called right before the meter that decides the trim, and the retry array really holds 100 entries.
26430253 / 26430625 have no set of failed wakes: the step must not match there, so the fix is off.

  python3 -I water_wake_sigdb_test.py BINARIES_DIR   (client-<build>/enshrouded.exe, server-<build>/enshrouded_server.exe)
  python3 -I water_wake_sigdb_test.py CLIENT_EXE SERVER_EXE
"""
import hashlib
import json
from pathlib import Path
import re
import struct
import sys
import unittest

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools/sigport"))
from peimg import Image
from sides import compose
from sigdb_check import HOLE, Resolver

STEP, RESET = "build/WaterMaintenance", "build/WaterSceneResetRequest"
FEATURE = "build.water_wake_retry"
NEEDS = {"symbols": {STEP, "@build/WaterMaintenance.failed", "@build/WaterMaintenance.retry"},
         "constants": {"build/water.sim_world", "build/water.wake_failed", "build/water.wake_failed_bits",
                       "build/water.wake_failed_capacity", "build/water.wake_retry_limit"}}
FIELDS = {
    "build/water.sim_world": 0x40,
    "build/water.wake_failed_bits": 0x12D8,
    "build/water.wake_failed_capacity": 0x12E0,
    "build/water.wake_retry_limit": 100,
    "build/water.wake_requests": 0x116C,
    "build/water.wake_failed": 0x1308,
    "build/water.active_chunks": 0x1020,
    "build/water.stored_chunks": 0x1048,
    "build/water.reload_scenes": 0x1098,
}
MODE = 0x3E5EC
BEFORE = {26430253, 26430625}  # older than the set of failed wakes
KNOWN = {27054636: 0x11AAD30, 27063612: 0x11AB810, 27093864: 0x11AAD90, 27234833: 0x11AB2C0, 27410447: 0x11AB510,
         27054986: 0x913EC0, 27094742: 0x914450, 27235125: 0x9142E0, 27410843: 0x9144C0}
RECORDS = {27410447, 27410843}
# WaterMaintenance's retry array: capacity 100, then the copy skipped when the set is larger and cannot grow the array.
RETRY = re.compile(rb"\x48\xc7\x85....\x64\x00\x00\x00\x48\x83\xf8\x64\x76.\x41\xb0\x01\x48\x8d\x8d....\xe8....\x84\xc0\x0f\x84", re.S)


def _wild(pattern):
    return HOLE.sub(
        lambda m: "??" if m.group(2) == "d8" else ("?? ??" if m.group(2) == "d16" else "?? ?? ?? ??"), pattern
    )


def _build_of(side, path):
    m = re.fullmatch(rf"{side}-(\d+)", path.parent.name)
    if m:
        return int(m.group(1))
    rec = ROOT / f"sigdb/builds/{side}/{hashlib.sha256(path.read_bytes()).hexdigest()}.json"
    return json.loads(rec.read_text())["steam_build"] if rec.is_file() else None


class WaterWakeSigdbTest(unittest.TestCase):
    def test_all_targets(self):
        self.assertTrue(TARGETS, "no target binaries supplied")
        for side, path in TARGETS:
            with self.subTest(side=side, exe=str(path)):
                image = Image(path)
                build = _build_of(side, path)
                tag = f"{side} {build or path.parent.name}"
                doc = {name: d for name, d, _ in compose(side)}["build.json"]
                for kind, names in NEEDS.items():
                    self.assertEqual(set(doc["features"][FEATURE][kind]), names, f"{tag}: {FEATURE} {kind}")
                for name, feature in doc["features"].items():  # the rest is lab only: no feature may need it
                    for key in (RESET, "build/water.wake_requests", "build/water.active_chunks", "build/water.stored_chunks",
                                "build/water.reload_scenes", "build/water.sim_mode"):
                        self.assertNotIn(key, feature.get("symbols", []) + feature.get("constants", []), f"{tag}: {name}")
                counts = {sym: [len(image.find(_wild(s["pattern"]))) for s in doc["symbols"][sym]["find"]] for sym in (STEP, RESET)}
                self.assertEqual(counts[RESET], [1], f"{tag}: {RESET}")
                symbols, fields, _ = Resolver(image, doc).run()
                self.assertEqual(fields["build/water.sim_mode"]["value"], MODE, f"{tag}: the mode byte")
                if build in BEFORE:
                    self.assertEqual(counts[STEP], [0], f"{tag}: {STEP} on a build without failed wakes")
                    for key in ("build/water.wake_failed", "build/water.wake_failed_bits", "build/water.wake_retry_limit"):
                        self.assertFalse(fields.get(key, {"ok": False})["ok"], f"{tag}: {key}")
                    print(f"{side:6s} {build} has no set of failed wakes, as expected")
                    continue
                self.assertEqual(counts[STEP], [1], f"{tag}: {STEP}")
                for key, expected in FIELDS.items():
                    self.assertTrue(fields[key]["ok"], f"{tag}: {key} failed: {fields[key]}")
                    self.assertEqual(fields[key]["value"], expected, f"{tag}: {key} drifted")
                step = symbols[STEP]["rva"]
                if build in KNOWN:
                    self.assertEqual(step, KNOWN[build], f"{tag}: reference RVA")
                self.assertEqual(len(RETRY.findall(bytes(image.img[step:step + 0x200]))), 1, f"{tag}: the 100-entry retry array")

                # The per-step caller: the step, then the meter (build/WaterUsedBudget) that decides the trim.
                meter = symbols["build/WaterUsedBudget"]["rva"]
                text, size = image.sections[".text"]
                code = bytes(image.img[text:text + size])
                pairs = 0
                for m in re.finditer(rb"\xe8(....)\x48\x8b.\xe8(....)", code, re.S):
                    at = text + m.start()
                    first = at + 5 + struct.unpack("<i", m.group(1))[0]
                    second = at + 13 + struct.unpack("<i", m.group(2))[0]
                    pairs += first == step and second == meter
                self.assertEqual(pairs, 1, f"{tag}: the maintenance step right before the meter")

                rec_path = ROOT / f"sigdb/builds/{side}/{hashlib.sha256(path.read_bytes()).hexdigest()}.json"
                if rec_path.is_file() and build in RECORDS:
                    rec = json.loads(rec_path.read_text())
                    self.assertIs(rec["features"][FEATURE], True, f"{tag}: record {FEATURE}")
                    self.assertEqual(int(rec["symbols"][STEP], 16), step, f"{tag}: record {STEP}")
                    for key, expected in (*FIELDS.items(), ("build/water.sim_mode", MODE)):
                        self.assertEqual(int(rec["constants"][key], 16), expected, f"{tag}: record {key}")
                print(f"{side:6s} {build} water wakes OK: step={step:#x}")


def _discover(argv):
    if len(argv) == 2 and Path(argv[1]).is_dir():
        found = []
        for d in sorted(Path(argv[1]).iterdir()):
            if d.name.startswith("client-") and (d / "enshrouded.exe").is_file():
                found.append(("client", d / "enshrouded.exe"))
            elif d.name.startswith("server-") and (d / "enshrouded_server.exe").is_file():
                found.append(("server", d / "enshrouded_server.exe"))
        return found
    if len(argv) == 3:
        return [("client", Path(argv[1])), ("server", Path(argv[2]))]
    raise SystemExit("usage: water_wake_sigdb_test.py CLIENT_EXE SERVER_EXE  OR  BINARIES_DIR")


if __name__ == "__main__":
    TARGETS = _discover(sys.argv)
    unittest.main(argv=sys.argv[:1])
