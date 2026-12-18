#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Read-only sigdb qualification of build.fog_job_overflow across the pinned Enshrouded binaries.

kiln.build keeps the Shroud-removal jobs the fog VoxelWorld's 16-slot job queue drops (more than 16 Flame Altar bases)
and pushes them again through the game's own push (docs/re/build.md §19). This checks, per exe: every top-level pattern
matches at most once and one of them exactly once, the feature resolves with the expected layout constants, the three
hooked functions start a .pdata entry, the queue's constructor still gives it 16 slots and no allocator (the drop this
fix exists for), the push's callers, and the reference RVAs of 1.0.2.5 (27410447 / 27410843) and 1.0.2.4.

  python3 -I fog_jobs_sigdb_test.py BINARIES_DIR        (client-<build>/enshrouded.exe, server-<build>/enshrouded_server.exe)
  python3 -I fog_jobs_sigdb_test.py CLIENT_EXE SERVER_EXE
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

FEATURE = "build.fog_job_overflow"
HOOKED = ("build/FogJobPush", "build/VoxelWorldUpdate", "build/VoxelWorldDestroy")

EXPECTED_CONSTANTS = {
    "build/fogq.jobs": 0x1AA0,
    "build/fogq.count": 0x08,
    "build/fogq.capacity": 0x10,
    "build/fogjob.size": 0x48,
    "build/fogjob.max": 0x0C,
    "build/fogjob.mask": 0x28,
}

# FogJobPush's strategies: [0] = the containment dedup codegen (1.0.2.5), [1] = the earlier equal-box codegen.
NEW_PUSH_BUILDS = {27410447, 27410843}

# Reference RVAs (docs/re/build.md §19): the hooked functions, the queue's constructor (VoxelWorld init) and the
# push's callers (the base-zone Shroud lift sync, two call sites).
KNOWN = {
    "client": {
        27410447: {
            "build/FogJobPush": 0x10F3830,
            "build/VoxelWorldUpdate": 0x10F52D0,
            "build/VoxelWorldDestroy": 0x10DA020,
            "init": 0x10D30B0,
            "push_callers": [0xEE06F8, 0xEE0BA3],
        },
        27234833: {
            "build/FogJobPush": 0x10F3670,
            "build/VoxelWorldUpdate": 0x10F50A0,
            "build/VoxelWorldDestroy": 0x10D9EA0,
            "init": 0x10D2FE0,
        },
        26430625: {
            "build/FogJobPush": 0x10CB110,
            "build/VoxelWorldUpdate": 0x10CCB40,
            "build/VoxelWorldDestroy": 0x10B1900,
        },
    },
    "server": {
        27410843: {
            "build/FogJobPush": 0x85A7D0,
            "build/VoxelWorldUpdate": 0x85C300,
            "build/VoxelWorldDestroy": 0x840BA0,
            "init": 0x8399D0,
            "push_callers": [0x978F48, 0x9793F3],
        },
        27235125: {
            "build/FogJobPush": 0x85A680,
            "build/VoxelWorldUpdate": 0x85C140,
            "build/VoxelWorldDestroy": 0x840A90,
            "init": 0x839970,
        },
        26430253: {
            "build/FogJobPush": 0x84FD60,
            "build/VoxelWorldUpdate": 0x851820,
            "build/VoxelWorldDestroy": 0x836130,
        },
    },
}

# The queue's constructor: mov qword [rcx + 0x1ab0], 16 (capacity: the 16 inline slots), after
# mov [rcx + 0x1ac0], r9 (the allocator) and mov [rcx + 0x1aa8], r9 (count), r9 zeroed by xor r9d, r9d.
CAP16 = re.compile(rb"[\x48\x49]\xc7[\x80-\x87]\xb0\x1a\x00\x00\x10\x00\x00\x00", re.S)
ALLOC_R9 = bytes.fromhex("4c 89 89 c0 1a 00 00")
COUNT_R9 = bytes.fromhex("4c 89 89 a8 1a 00 00")
XOR_R9 = bytes.fromhex("45 33 c9")

TARGETS = []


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


def _function_of(entries, rva):
    for begin, end, _ in entries:
        if begin <= rva < end:
            return begin, end
    return None


def _callers(image, target):
    text, base = image.text, image.text_va
    found = []
    for m in re.finditer(rb"\xe8", text):
        o = m.start()
        if o + 5 > len(text):
            break
        if base + o + 5 + struct.unpack_from("<i", text, o + 1)[0] == target:
            found.append(base + o)
    return found


class FogJobsSigdbTest(unittest.TestCase):
    def test_all_targets(self):
        self.assertTrue(TARGETS, "no target binaries supplied")
        for side, path in TARGETS:
            with self.subTest(side=side, exe=str(path)):
                image = Image(path)
                build = _build_of(side, path)
                tag = f"{side} {build or path.parent.name}"
                doc = {name: d for name, d, _ in compose(side)}["build.json"]
                self.assertEqual(sorted(doc["features"][FEATURE]["symbols"]), sorted([
                    "build/FogJobPush", "@build/FogJobPush.queue", "@build/FogJobPush.job",
                    "build/VoxelWorldUpdate", "@build/VoxelWorldUpdate.jobs",
                    "build/VoxelWorldDestroy", "@build/VoxelWorldDestroy.jobs",
                ]))

                # Top-level patterns: none ambiguous, one exact.
                which = {}
                for sym in HOOKED:
                    counts = [len(image.find(_wild(s["pattern"]))) for s in doc["symbols"][sym]["find"]]
                    self.assertTrue(all(c <= 1 for c in counts), f"{tag}: {sym} ambiguous {counts}")
                    self.assertIn(1, counts, f"{tag}: {sym} matched nowhere")
                    which[sym] = counts.index(1)
                if build is not None:
                    self.assertEqual(which["build/FogJobPush"], 0 if build in NEW_PUSH_BUILDS else 1,
                                     f"{tag}: push codegen")

                # The production resolver: every probe and the votes.
                symbols, fields, features = Resolver(image, doc).run()
                self.assertTrue(features[FEATURE], f"{tag}: {FEATURE} off")
                for key, expected in EXPECTED_CONSTANTS.items():
                    self.assertTrue(fields[key]["ok"], f"{tag}: {key} failed: {fields[key]}")
                    self.assertEqual(fields[key]["value"], expected, f"{tag}: {key} drifted")

                # Hooked functions start a RUNTIME_FUNCTION (the gate's detours need a real function start).
                pdata = _pdata(image)
                starts = {b for b, _, _ in pdata}
                for sym in HOOKED:
                    self.assertIn(symbols[sym]["rva"], starts, f"{tag}: {sym} not a .pdata function start")

                # The constructor still gives the queue 16 inline slots and no allocator: the 17th job is dropped.
                hits = [image.text_va + m.start() for m in CAP16.finditer(image.text)]
                self.assertEqual(len(hits), 1, f"{tag}: queue constructor sites {[hex(h) for h in hits]}")
                init = _function_of(pdata, hits[0])
                self.assertIsNotNone(init)
                body = bytes(image.img[init[0]:hits[0]])
                self.assertIn(ALLOC_R9, body[-0x40:], f"{tag}: allocator store moved")
                self.assertIn(COUNT_R9, body[-0x40:], f"{tag}: count store moved")
                self.assertIn(XOR_R9, body[:body.find(ALLOC_R9)], f"{tag}: r9 not zeroed before the allocator store")

                callers = _callers(image, symbols["build/FogJobPush"]["rva"])
                self.assertTrue(callers, f"{tag}: FogJobPush has no direct callers")

                known = KNOWN[side].get(build, {})
                for sym in HOOKED:
                    if sym in known:
                        self.assertEqual(symbols[sym]["rva"], known[sym], f"{tag}: {sym}")
                if "init" in known:
                    self.assertEqual(init[0], known["init"], f"{tag}: queue constructor")
                if "push_callers" in known:
                    self.assertEqual(callers, known["push_callers"], f"{tag}: FogJobPush callers")

                rec_path = ROOT / f"sigdb/builds/{side}/{hashlib.sha256(path.read_bytes()).hexdigest()}.json"
                if rec_path.is_file() and build in NEW_PUSH_BUILDS:
                    rec = json.loads(rec_path.read_text())
                    self.assertTrue(rec["features"][FEATURE], f"{tag}: build record lacks {FEATURE}")
                    for sym in HOOKED:  # the record lists named symbols, no @ probes
                        self.assertEqual(int(rec["symbols"][sym], 16), symbols[sym]["rva"], f"{tag}: record {sym}")
                    for key, value in EXPECTED_CONSTANTS.items():
                        self.assertEqual(int(rec["constants"][key], 16), value, f"{tag}: record {key}")

                print(
                    f"{side:6s} {build} {FEATURE} OK: push={symbols['build/FogJobPush']['rva']:#x} "
                    f"(find[{which['build/FogJobPush']}]) update={symbols['build/VoxelWorldUpdate']['rva']:#x} "
                    f"destroy={symbols['build/VoxelWorldDestroy']['rva']:#x} init={init[0]:#x} "
                    f"callers={[hex(c) for c in callers]}"
                )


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
    raise SystemExit("usage: fog_jobs_sigdb_test.py CLIENT_EXE SERVER_EXE  OR  BINARIES_DIR")


if __name__ == "__main__":
    TARGETS = _discover(sys.argv)
    unittest.main(argv=sys.argv[:1])
