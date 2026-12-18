#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Read-only sigdb qualification of build.water_store_dynamic across the pinned Enshrouded binaries.

kiln.build grows the water simulation's TLSF heap "WaterData_Server" when it fills (docs/re/world.md "The water store").
This checks, per exe: every top-level pattern matches at most once and one of them exactly once, the feature resolves
with the expected constants (190 MiB heap at handle + 8, flags 0; the meter's heap and sub-heap), the hooked functions
start a .pdata entry, the create function names the heap "WaterData_Server" and passes allocator flags 0 (the reason a
full heap is the game's Fallback heap or its fatal error, not null), the meter function is the World Capacity fraction
(two AllocatorGetStats calls), the trim check compares it with 0.9 and resets the radius to 100, and the reference RVAs.

  python3 -I water_store_dynamic_sigdb_test.py BINARIES_DIR   (client-<build>/enshrouded.exe, server-<build>/enshrouded_server.exe)
  python3 -I water_store_dynamic_sigdb_test.py CLIENT_EXE SERVER_EXE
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

FEATURE = "build.water_store_dynamic"
HOOKED = ("build/WaterHeapCreate", "build/WaterUsedBudget")
TOP = HOOKED + ("build/WaterTrimCheck",)

EXPECTED_CONSTANTS = {
    "build/water.heap_alloc": 0x08,
    "build/water.heap_size": 0xBE00000,
    "build/water.sim_heap": 0x10,
    "build/water.sim_subheap": 0xD308,
    "build/water.sim_world": 0x40,
}
# The trim radius's offset in the water world moved once (lab-only; the debug line reads it from sigdb per build).
TRIM_RADIUS = {26430625: 0x12EC, 26430253: 0x12EC}
TRIM_RADIUS_NOW = 0x132C

# Reference RVAs (found by hand on every pinned build, docs/re/world.md "The water store").
KNOWN = {
    "client": {
        26430625: (0x110E840, 0x10F2A00, 0x10FD670),
        27054636: (0x1138510, 0x111B6D0, 0x1126AA0),
        27063612: (0x1138FF0, 0x111C1B0, 0x1127580),
        27093864: (0x1138570, 0x111B730, 0x1126B00),
        27234833: (0x1138AA0, 0x111BC60, 0x1127030),
        27410447: (0x1138CF0, 0x111BEB0, 0x1127280),
    },
    "server": {
        26430253: (0x894030, 0x877950, 0x8827E0),
        27054986: (0x8A02B0, 0x882BD0, 0x88E1C0),
        27094742: (0x8A0840, 0x883160, 0x88E750),
        27235125: (0x8A06D0, 0x882FF0, 0x88E5E0),
        27410843: (0x8A08B0, 0x8831D0, 0x88E7C0),
    },
}
NEW_BUILDS = {27410447, 27410843}  # their build records are refreshed with the feature

# In WaterHeapCreate: lea rax, [rip + "WaterData_Server"] then the TLSF create with r9d = 0 (xor r9d, r9d).
NAME = b"WaterData_Server"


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


def _pdata(image):
    start, size = image.sections[".pdata"]
    return [struct.unpack_from("<III", image.img, p) for p in range(start, start + size - 11, 12)]


def _rip_targets(image, begin, end):
    """RVAs that the lea reg, [rip + disp32] instructions in [begin, end) load."""
    body = bytes(image.img[begin:end])
    out = []
    for m in re.finditer(rb"[\x48\x4c]\x8d[\x05\x0d\x15\x1d\x25\x2d\x35\x3d]", body):
        o = m.start()
        if o + 7 <= len(body):
            out.append(begin + o + 7 + struct.unpack_from("<i", body, o + 3)[0])
    return out


def _calls(image, begin, end):
    body = bytes(image.img[begin:end])
    return [begin + o + 5 + struct.unpack_from("<i", body, o + 1)[0]
            for o in (m.start() for m in re.finditer(rb"\xe8", body)) if o + 5 <= len(body)]


class WaterStoreSigdbTest(unittest.TestCase):
    def test_all_targets(self):
        self.assertTrue(TARGETS, "no target binaries supplied")
        for side, path in TARGETS:
            with self.subTest(side=side, exe=str(path)):
                image = Image(path)
                build = _build_of(side, path)
                tag = f"{side} {build or path.parent.name}"
                doc = {name: d for name, d, _ in compose(side)}["build.json"]
                feature = doc["features"][FEATURE]
                for sym in ("build/WaterHeapCreate", "@build/WaterHeapCreate.fields", "build/WaterUsedBudget",
                            "@build/WaterUsedBudget.fields", "build/TlsfAllocatorDestroy", "build/TlsfAddPool",
                            "build/TlsfFree"):
                    self.assertIn(sym, feature["symbols"], f"{tag}: {FEATURE} lacks {sym}")
                # The trim check is lab-only: no feature may need it.
                self.assertNotIn("build/WaterTrimCheck", feature["symbols"])
                self.assertNotIn("build/water.trim_radius", feature["constants"])

                # Top-level patterns: none ambiguous, one exact.
                for sym in TOP:
                    counts = [len(image.find(_wild(s["pattern"]))) for s in doc["symbols"][sym]["find"]]
                    self.assertTrue(all(c <= 1 for c in counts), f"{tag}: {sym} ambiguous {counts}")
                    self.assertIn(1, counts, f"{tag}: {sym} matched nowhere")

                # The production resolver: every probe and the votes.
                symbols, fields, features = Resolver(image, doc).run()
                self.assertTrue(features[FEATURE], f"{tag}: {FEATURE} off")
                for key, expected in EXPECTED_CONSTANTS.items():
                    self.assertTrue(fields[key]["ok"], f"{tag}: {key} failed: {fields[key]}")
                    self.assertEqual(fields[key]["value"], expected, f"{tag}: {key} drifted")
                radius = fields["build/water.trim_radius"]
                self.assertTrue(radius["ok"], f"{tag}: build/water.trim_radius failed: {radius}")
                if build in KNOWN[side]:
                    self.assertEqual(radius["value"], TRIM_RADIUS.get(build, TRIM_RADIUS_NOW), f"{tag}: trim radius")

                pdata = _pdata(image)
                ends = {b: e for b, e, _ in pdata}
                for sym in TOP:
                    self.assertIn(symbols[sym]["rva"], ends, f"{tag}: {sym} not a .pdata function start")

                # WaterHeapCreate names its heap "WaterData_Server" and makes it with allocator flags 0.
                create = symbols["build/WaterHeapCreate"]["rva"]
                names = [t for t in _rip_targets(image, create, create + 0x100)
                         if bytes(image.img[t:t + len(NAME) + 1]) == NAME + b"\0"]
                self.assertEqual(len(names), 1, f"{tag}: the heap's name")
                site = bytes(image.img[create:create + 0x100]).find(bytes.fromhex("45 33 c9 41 b8 00 00 e0 0b"))
                self.assertGreater(site, 0, f"{tag}: TLSF create with flags 0 and 0xbe00000 bytes")

                # WaterUsedBudget reads both heaps' stats (AllocatorGetStats twice).
                budget = symbols["build/WaterUsedBudget"]["rva"]
                stats = symbols["build/AllocatorGetStats"]["rva"]
                self.assertEqual(_calls(image, budget, ends[budget]).count(stats), 2, f"{tag}: meter's stats calls")

                # The trim check: the meter, comiss against 0.9, then radius = 100.
                trim = symbols["build/WaterTrimCheck"]["rva"]
                self.assertIn(budget, _calls(image, trim, trim + 0x10), f"{tag}: trim check calls the meter")
                body = bytes(image.img[trim:trim + 0x40])
                k = body.find(b"\x0f\x2f\x05")
                self.assertGreater(k, 0, f"{tag}: comiss")
                c = trim + k + 7 + struct.unpack_from("<i", body, k + 3)[0]
                self.assertAlmostEqual(struct.unpack_from("<f", image.img, c)[0], 0.9, places=6, msg=f"{tag}: 0.9")

                known = KNOWN[side].get(build)
                if known:
                    self.assertEqual(tuple(symbols[s]["rva"] for s in TOP), known, f"{tag}: reference RVAs")

                rec_path = ROOT / f"sigdb/builds/{side}/{hashlib.sha256(path.read_bytes()).hexdigest()}.json"
                if rec_path.is_file() and build in NEW_BUILDS:
                    rec = json.loads(rec_path.read_text())
                    self.assertTrue(rec["features"][FEATURE], f"{tag}: build record lacks {FEATURE}")
                    for sym in HOOKED:
                        self.assertEqual(int(rec["symbols"][sym], 16), symbols[sym]["rva"], f"{tag}: record {sym}")
                    for key in ("build/water.heap_alloc", "build/water.heap_size", "build/water.sim_heap",
                                "build/water.sim_subheap"):
                        self.assertEqual(int(rec["constants"][key], 16), EXPECTED_CONSTANTS[key], f"{tag}: record {key}")

                print(f"{side:6s} {build} {FEATURE} OK: create={create:#x} meter={budget:#x} trim={trim:#x}")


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
    raise SystemExit("usage: water_store_dynamic_sigdb_test.py CLIENT_EXE SERVER_EXE  OR  BINARIES_DIR")


if __name__ == "__main__":
    TARGETS = _discover(sys.argv)
    unittest.main(argv=sys.argv[:1])
