#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Read-only sigdb qualification of kiln.build's room for animated bodies on the two newest pinned game builds.

build.body_store_dynamic (both exes) and build.body_store_display (a player's own two heaps), docs/re/build.md §20. This
checks: every pattern matches exactly once, the values the C++ side uses, that the hooked function starts a .pdata entry and
has the callers it should (one on a dedicated server; one for a hosted world and two for a player's own on the client), that
the three heaps carry the names body_store.h looks for with the sizes sigdb has, that the store's object is what the call
answers (the caller keeps it), that the build records agree, and that only these two builds are measured (older ones stay off).

  python3 -I body_store_sigdb_test.py BINARIES_DIR   (client-<build>/enshrouded.exe, server-<build>/enshrouded_server.exe)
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
sys.path.insert(0, str(ROOT / "tools/registrygen"))
from regmap_check import TypeDb

DIR = None

SERVER_FEATURE, CLIENT_FEATURE = "build.body_store_dynamic", "build.body_store_display"
CREATE = "build/AnimatedBodiesCreate"
VALUES = {"params_type": 0x31, "params_count": 0x28, "records": 0x30, "records_data": 8, "records_count": 0x48,
          "records_slots": 0x38, "record_size": 0xFD0, "record_graph": 0x550, "server_heap": 0x2C00000, "count": 0x800}
CLIENT_VALUES = {"client_heap": 0x1900000, "prediction_heap": 0x1000000}
# create, its callers (found by hand)
KNOWN = {("client", 27410447): (0x926DD0, {0x4A220B, 0x853EA8, 0x853ED3}), ("server", 27410843): (0x75F120, {0x237ADB})}
HEAPS = {"client": {b"AnimationGraph_Server": 0x2C00000, b"AnimationGraph_Client": 0x1900000, b"AnimationGraph_Prediction": 0x1000000},
         "server": {b"AnimationGraph_Server": 0x2C00000}}


def _wild(pattern):
    return HOLE.sub(lambda m: {"d8": "??", "d16": "?? ??"}.get(m.group(2), "?? ?? ?? ??"), pattern)


def _record(side, path):
    rec = ROOT / f"sigdb/builds/{side}/{hashlib.sha256(path.read_bytes()).hexdigest()}.json"
    return json.loads(rec.read_text()) if rec.is_file() else None


class BodyStoreSigdbTest(unittest.TestCase):
    def test_newest_builds(self):
        if DIR is None:
            self.skipTest("pass BINARIES_DIR to check the two executables")
        for (side, build), (create, callers) in KNOWN.items():
            path = DIR / f"{side}-{build}" / ("enshrouded.exe" if side == "client" else "enshrouded_server.exe")
            with self.subTest(exe=str(path)):
                self._check(side, build, path, create, callers)

    def _check(self, side, build, path, known_create, known_callers):
        image, tag = Image(path), f"{side} {build}"
        parts = {name: d for name, d, _ in compose(side)}
        doc = parts["body-store.json"]
        for name in (CREATE,) + (("@build/AnimatedBodiesClientHeap",) if side == "client" else ()):
            counts = [len(image.find(_wild(s["pattern"]))) for s in doc["symbols"][name]["find"]]
            self.assertEqual(counts, [1] * len(counts), f"{tag}: {name}")
        # with kiln.build's own file: the TlsfAllocator names the feature shares with the other grown heaps
        doc = {part: {**parts["build.json"][part], **doc[part]} for part in ("symbols", "constants", "features")}
        symbols, fields, features = Resolver(image, doc).run()
        self.assertTrue(features[SERVER_FEATURE], f"{tag}: {SERVER_FEATURE} off")
        self.assertEqual(features.get(CLIENT_FEATURE), True if side == "client" else None, f"{tag}: {CLIENT_FEATURE}")
        for name, want in {**VALUES, **(CLIENT_VALUES if side == "client" else {})}.items():
            got = fields[f"build/bodies.{name}"]
            self.assertTrue(got["ok"] and got["value"] == want, f"{tag}: build/bodies.{name} {got}")

        create = symbols[CREATE]["rva"]
        begin, size = image.sections[".pdata"]
        starts = {struct.unpack_from("<I", image.img, p)[0] for p in range(begin, begin + size - 11, 12)}
        self.assertIn(create, starts, f"{tag}: not a function start")
        text, text_size = image.sections[".text"]
        code = bytes(image.img[text:text + text_size])
        callers = {text + m.start() for m in re.finditer(rb"\xe8", code) if m.start() + 5 <= len(code)
                   and text + m.start() + 5 + struct.unpack_from("<i", code, m.start() + 1)[0] == create}
        self.assertEqual((create, callers), (known_create, known_callers), f"{tag}: create and its callers")
        for site in callers:  # the caller keeps the answer: mov [reg + field], rax within the next instructions
            self.assertRegex(code[site - text + 5:site - text + 20], re.compile(rb"\x48\x89[\x80-\xbf]", re.S), f"{tag}: {site:#x} drops the answer")

        # Each heap's name is loaded a few instructions before its size (mov r8d, size).
        for name, heap in HEAPS[side].items():
            at = bytes(image.img).find(name + b"\0")
            self.assertGreater(at, 0, f"{tag}: {name}")
            near = [m.start() for m in re.finditer(re.escape(b"\x41\xb8" + struct.pack("<I", heap)), code)
                    if any(o + 7 + struct.unpack_from("<i", code, o + 3)[0] + text == at
                           for o in range(max(0, m.start() - 0x60), m.start() + 6)
                           if code[o] in (0x48, 0x4C) and code[o + 1] == 0x8D and code[o + 2] & 0xC7 == 5)]
            self.assertTrue(near, f"{tag}: {name.decode()} is not made with {heap:#x} bytes")

        rec = _record(side, path)
        self.assertIsNotNone(rec, f"{tag}: no build record")
        db = TypeDb([], hashlib.sha256(path.read_bytes()).hexdigest(), side)
        db.exe_path = str(path)
        self.assertIn(CREATE, db.hook_names(ROOT), f"{tag}: registry disagrees with sigdb")
        self.assertTrue(rec["features"].get(SERVER_FEATURE), f"{tag}: the record lacks {SERVER_FEATURE}")
        self.assertEqual(int(rec["symbols"][CREATE], 16), create, f"{tag}: the record's {CREATE}")
        print(f"{tag}: create {create:#x}, {len(callers)} caller(s), heaps {', '.join(n.decode() for n in HEAPS[side])}")

    def test_only_the_newest_builds_are_measured(self):
        """The C++ side asks qualified/<feature>: older pinned builds match the patterns too and stay off."""
        shas = {}
        for side, build in KNOWN:
            for rec_path in (ROOT / f"sigdb/builds/{side}").glob("*.json"):
                if json.loads(rec_path.read_text()).get("steam_build") == build:
                    shas[side] = rec_path.stem
        want = {f"build/bodies.{k}": v for k, v in VALUES.items()}
        docs = {side: {name: d for name, d, _ in compose(side)}["body-store.json"] for side in ("client", "server")}
        for side in docs:
            rows = {b["exe_sha256"]: b["constants"] for b in docs[side]["features"][SERVER_FEATURE]["qualification"]["builds"]}
            self.assertEqual(rows, {shas["client"]: want, shas["server"]: want}, side)
        rows = docs["client"]["features"][CLIENT_FEATURE]["qualification"]["builds"]
        self.assertEqual({b["exe_sha256"]: b["constants"] for b in rows},
                         {shas["client"]: {f"build/bodies.{k}": v for k, v in CLIENT_VALUES.items()}})


if __name__ == "__main__":
    if len(sys.argv) > 2 or (len(sys.argv) == 2 and not Path(sys.argv[1]).is_dir()):
        raise SystemExit("usage: body_store_sigdb_test.py BINARIES_DIR")
    if len(sys.argv) == 2:
        DIR = Path(sys.argv[1])
    unittest.main(argv=sys.argv[:1])
