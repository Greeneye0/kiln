#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Read-only qualification of the v6 writer detour, from offline executable copies."""
import hashlib
import json
from pathlib import Path
import struct
import sys
import unittest

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools/sigport"))
from peimg import Image
from sides import compose
from sigdb_check import Resolver
sys.path.insert(0, str(ROOT / "tools/kfc"))
from kfc.refl import extract

BUILDS = {
    "client": (27234833, 0x10e1820, 0x10e0f20),
    "server": (27235125, 0x848430, 0x847b30),
}


class VoxelSaveRecordTest(unittest.TestCase):
    def test_writer(self):
        for side, (build, wrapper, writer) in BUILDS.items():
            with self.subTest(side=side):
                path = Path(EXES[side])
                digest = hashlib.sha256(path.read_bytes()).hexdigest()
                record = json.loads((ROOT / f"sigdb/builds/{side}/{digest}.json").read_text())
                self.assertEqual(record["steam_build"], build)
                image = Image(path)
                doc = next(d for name, d, _ in compose(side) if name == "build.json")
                name = "build/VoxelSaveRecord"
                anchor = doc["symbols"][name]
                self.assertEqual(image.find(anchor["find"][0]["pattern"]), [writer])
                feature = "build.voxel_save"
                symbols, _, features = Resolver(image, {"symbols": {name: anchor},
                                                       "features": {feature: doc["features"][feature]}}).run()
                self.assertTrue(features[feature])
                self.assertEqual(symbols[name]["rva"], writer)
                start, size = image.sections[".pdata"]
                self.assertTrue(any(struct.unpack_from("<I", image.img, p)[0] == writer
                                    for p in range(start, start + size - 11, 12)))
                # Per-record wrapper forwards the store, aligned bounds and material GUIDs.
                self.assertEqual(image.img[wrapper + 8:wrapper + 15], bytes.fromhex("4c 8d 8a bc 01 00 00"))
                self.assertEqual(image.img[wrapper + 25:wrapper + 32], bytes.fromhex("48 8b 92 20 12 00 00"))
                self.assertEqual(image.img[wrapper + 42], 0xe8)
                self.assertEqual(wrapper + 47 + struct.unpack_from("<i", image.img, wrapper + 43)[0], writer)
                self.assertEqual(image.img[writer + 0x9d:writer + 0xa1], bytes.fromhex("c6 04 01 06"))
                types = {t["name"]: t for t in extract(path)["types"]}
                self.assertEqual(types["keen::ecs::Level"]["size"], 16)
                for kind, fields in (("AttributeComponent", {"rootId": (0, 4), "storageOffset": (4, 2),
                                                             "flags": (6, 1), "storageCount": (7, 1)}),
                                     ("Level", {"dataStorage": (8, 8)})):
                    actual = {f["name"]: (f["offset"], types[f["type"]]["size"])
                              for f in types["keen::ecs::" + kind]["fields"] if f["name"] in fields}
                    self.assertEqual(actual, fields)
                flags = {v["name"]: v["value"] for v in types["keen::ecs::AttributeFlags"]["values"]}
                self.assertLess(flags["Initialized"], 8)
                for dependency in ("build.persist", "build.zones", "build.block_provenance"):
                    self.assertTrue(record["features"][dependency], dependency)
                print(f"{side} {build} {name} {writer:#x}, unique v6 entry")


if __name__ == "__main__":
    if len(sys.argv) != 3:
        raise SystemExit("usage: voxel_save_sigdb_test.py CLIENT_EXE SERVER_EXE")
    EXES = dict(zip(BUILDS, sys.argv[1:]))
    unittest.main(argv=sys.argv[:1])
