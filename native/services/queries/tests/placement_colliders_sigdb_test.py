# SPDX-License-Identifier: MIT
"""Offline Hotfix 9 comparison of the two placement queries in dedicated and hosted worlds.

    python3 -I native/services/queries/tests/placement_colliders_sigdb_test.py --binaries DIR

DIR contains {server,client}-BUILD/enshrouded[_server].exe for both pairs below. All four are
required. Reads the files only. Residency and overlap never establish collider registration.
"""
import argparse
import copy
import hashlib
import json
from pathlib import Path
import struct
import sys
import unittest

ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools/sigport"))
from peimg import Image  # noqa: E402
from qualify import baseline_entry  # noqa: E402
from sides import merged  # noqa: E402
from sigdb_check import Resolver  # noqa: E402

VOLUME, RESIDENCY = "queries.collider_volume", "queries.collider_residency"
ENTRY = ("queries/ColliderVolume", "build/VoxelGridReady", "build/VoxelGridRead")
# Steam build -> (entry RVAs, box constructor, movement_collider, caller of ProgramRunner)
BUILDS = {
    "server": {
        27235125: ((0x645010, 0xa56c20, 0xa515f0), 0x1ebc0, 0x1006b0, 0x64cba0),
        27410843: ((0x645070, 0xa56e00, 0xa517d0), 0x1ebc0, 0x100700, 0x64cc00),
    },
    "client": {
        27234833: ((0x9ac1a0, 0xaa1040, 0xa9ba10), 0x3d410, 0x342c70, 0x9b3d30),
        27410447: ((0x9ac270, 0xaa1110, 0xa9bae0), 0x3d410, 0x342c70, 0x9b3e00),
    },
}


def definitions(side):
    """Keep the queries and their constant producers, including the scoped voxel probes."""
    doc = merged(ROOT / f"sigdb/symbols/{side}.json")
    symbols = (
        ENTRY[0], ENTRY[2], "@speed/CastShape.box", "build/SetVoxelInterface", "build/VoxelWrite",
        "@build/VoxelInterface.build", "@build/SetVoxelInterface.fields", "@build/VoxelGridReady.tile",
        "@build/VoxelTileReady.fields", "@build/VoxelWrite.commit",
        "GetComponent", "GetEntityTransform", "GetTemplateComponent", "SpawnWrapper", "WorldDestroy",
    )
    features = {name: doc["features"][name] for name in (VOLUME, RESIDENCY)}
    constants = {c: doc["constants"][c] for feature in features.values() for c in feature["constants"]}
    return dict(features=features, constants=constants, symbols={s: doc["symbols"][s] for s in symbols})


class PlacementColliders(unittest.TestCase):
    def check_refusals(self, image, doc, entries):
        # VoxelGridRead is also captured by the interface builder, but its own
        # wrapper.world capture is required independently of that address.
        damaged = copy.copy(image)
        damaged.img = bytearray(image.img)
        for at, missing in zip(entries, (VOLUME, RESIDENCY, RESIDENCY)):
            damaged.img[at] ^= 0xff
            _, _, after = Resolver(damaged, doc).run()
            self.assertEqual(after, {key: key != missing for key in (VOLUME, RESIDENCY)}, hex(at))
            damaged.img[at] ^= 0xff

    def check_paths(self, image, record, sites, symbols):
        def call(at):
            self.assertEqual(image.img[at], 0xe8, hex(at))
            return at + 5 + struct.unpack_from("<i", image.img, at + 1)[0]

        def scalar(at, opcode, expected):
            self.assertEqual(image.img[at:at + 4], bytes.fromhex(opcode))
            target = at + 8 + struct.unpack_from("<i", image.img, at + 4)[0]
            self.assertEqual(image.img[target:target + 4], struct.pack("<f", expected))

        entries, box, movement, workers = sites
        for key, rva in zip(ENTRY, entries):
            self.assertEqual(symbols[key]["rva"], rva, key)
            self.assertEqual(record["symbols"][key], hex(rva), key)
        volume, ready, _ = entries
        self.assertEqual(call(volume + 0x51), volume + 0x70)  # Jolt overlap
        self.assertEqual(call(volume + 0x62), volume - 0x3a0)  # fallback
        scalar(box + 0x90, "f3 0f 10 25", 0.02)  # convex radius ceiling in metres
        helper = call(movement + 0x295)
        self.assertEqual(call(helper + 0x67), ready)
        scalar(call(helper + 0x76) + 0xb, "f3 0f 59 05", 2**-32)  # scene mask scale
        tile = call(ready + 0x1c)
        self.assertEqual(tile, symbols["build/VoxelTileReady"]["rva"])
        resource = call(tile + 0x67)
        self.assertEqual(resource, call(tile + 0x195))  # global task and level tile
        self.assertEqual(call(resource + 0x82), call(tile + 0x28))  # same read lock
        self.assertEqual(hex(call(workers + 0x196)), record["symbols"]["types/ProgramRunner"])

    def test_profiles(self):
        expected = {}
        for side, builds in BUILDS.items():
            doc = definitions(side)
            for build, sites in builds.items():
                with self.subTest(side=side, build=build):
                    filename = "enshrouded_server.exe" if side == "server" else "enshrouded.exe"
                    path = self.binaries / f"{side}-{build}" / filename
                    sha = hashlib.sha256(path.read_bytes()).hexdigest()
                    record = json.loads((ROOT / f"sigdb/builds/{side}/{sha}.json").read_text())
                    self.assertEqual((sha, side, build, True),
                                     (record["sha256"], record["side"], record["steam_build"], record["verified"]))
                    image = Image(path)
                    symbols, constants, resolved = Resolver(image, doc).run()
                    self.check_paths(image, record, sites, symbols)
                    grants = record.get("qualified", {})
                    self.assertNotIn("queries.collider_registration", grants)
                    for key, count in ((VOLUME, 9), (RESIDENCY, 27)):
                        feature = doc["features"][key]
                        self.assertTrue(resolved[key] and record["features"][key], key)
                        for hold in record.get("holds", []):
                            self.assertNotEqual(hold.get("feature"), key)
                            self.assertNotIn(hold.get("capability"), (key, "qualified/" + key))
                        values = {c: constants[c]["value"] for c in feature["constants"]}
                        self.assertEqual(len(values), count)
                        self.assertEqual(values, {c: int(record["constants"][c], 16) for c in values})
                        self.assertEqual(values, expected.setdefault(key, values))
                        row = baseline_entry(feature, sha)
                        if side == "server":
                            self.assertIsNotNone(row, key)
                            self.assertEqual(row["steam_build"], build)
                            # The previous volume entry predates the additional shape type pin.
                            if build == 27235125 and key == VOLUME:
                                values = {c: v for c, v in values.items() if c != "speed/cast.box"}
                            self.assertEqual(row["constants"], values)
                        else:
                            self.assertIsNone(row)
                            self.assertEqual(grants[key]["level"], "static")
                    self.check_refusals(image, doc, sites[0])
                    print(f"PASS {side} {build} {sha} overlap + residency, 36 constants, 3 refusals")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--binaries", required=True, type=Path)
    PlacementColliders.binaries = parser.parse_args().binaries
    unittest.main(argv=[sys.argv[0]], verbosity=2)
