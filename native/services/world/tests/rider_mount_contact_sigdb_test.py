#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The places where a rider holds their creature back (docs/re/rider-mount-contact.md) on every measured executable.

python3 -I native/services/world/tests/rider_mount_contact_sigdb_test.py

Each feature resolves from the executable's own bytes, each place is found exactly once, the second id's place lies in
the movement step behind its choice, the hit list's count is where the sweep's frame has it, and the push's place
follows its lookup of a found creature. It reads files only;
nothing is launched or written. Without any game executable it is skipped; with them, every listed build must be there.
"""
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
# build directory -> the sweep's hit count, from its frame
BUILDS = {
    "server-26430253": 0x1BD8, "server-27054986": 0x1C48, "server-27094742": 0x1C48, "server-27235125": 0x1C48,
    "server-27410843": 0x1C48,
    "client-26430625": 0x1BD8, "client-27054636": 0x1C48, "client-27063612": 0x1C48, "client-27093864": 0x1C48,
    "client-27234833": 0x1C48, "client-27410447": 0x1C48,
}
FEATURES = ("world.rider_mount_ids", "world.rider_mount_sweep", "world.rider_mount_push")
STEP, ID, SWEEP = "rules/ResolveActorCollider", "world/RiderContactId", "world/RiderContactSweep"
PUSH = "world/RiderContactPush"


def needed(doc):
    """The definitions the features need, with the scopes they use and the symbols that capture their constants."""
    features = {f: doc["features"][f] for f in FEATURES}
    constants = {c for f in features.values() for c in f["constants"]}
    pending = [s for f in features.values() for s in f["symbols"]]
    pending += [n for n, d in doc["symbols"].items()
                if any("{" + c + ":" in f["pattern"] for f in d.get("find", []) for c in constants)]
    symbols = {}
    while pending:
        name = pending.pop()
        if name in symbols or name not in doc["symbols"]:
            continue
        symbols[name] = doc["symbols"][name]
        pending += [f["scope"]["symbol"] for f in symbols[name]["find"] if "scope" in f]
    return {"symbols": symbols, "constants": {c: doc["constants"][c] for c in constants if c in doc["constants"]},
            "features": features}


class RiderMountContactSigdb(unittest.TestCase):
    def test_every_build(self):
        seen = 0
        for build, hits in BUILDS.items():
            side = build.split("-")[0]
            exe = BIN / build / ("enshrouded_server.exe" if side == "server" else "enshrouded.exe")
            if not exe.is_file():
                continue
            seen += 1
            with self.subTest(build=build):
                image = Image(exe)
                symbols, constants, features = Resolver(image, needed(merged(ROOT / f"sigdb/symbols/{side}.json"))).run()
                for feature in FEATURES:
                    self.assertTrue(features.get(feature), f"{build}: {feature}: " + str(
                        {n: r for n, r in {**symbols, **constants}.items() if not r.get("ok")}))
                self.assertEqual(hits, constants["world/riderContact.hits"]["value"])
                self.assertEqual(104, constants["queries/hit.stride"]["value"])
                self.assertEqual(4, constants["queries/hit.entity"]["value"])
                self.assertEqual(0xBF8, constants["world/actor.state"]["value"])
                step, at = symbols[STEP]["rva"], symbols[ID]["rva"]
                self.assertEqual(0x31D, at - step, "the second id's place in the movement step")
                # behind the choice: the last instruction of the empty way is `mov ebx, [rip]`, then the two ways meet
                self.assertEqual(b"\x8b\x1d", bytes(image.img[at - 6:at - 4]))
                sweep = symbols[SWEEP]["rva"]
                self.assertEqual(0xE8, image.img[sweep - 5], "the sweep's place follows the shape search")
                self.assertEqual(b"\x48\x8b\x8d" + struct.pack("<I", hits), bytes(image.img[sweep:sweep + 7]))
                push = symbols[PUSH]["rva"]
                self.assertEqual(0x20, constants["world/riderContact.found"]["value"])
                self.assertEqual(0xE8, image.img[push - 5], "the push's place follows its lookup")
                # the answer is taken into r14 and a null one skips the creature
                self.assertEqual(b"\x4c\x8b\xf0\x48\x85\xc0\x0f\x84", bytes(image.img[push:push + 8]))
        if not seen:
            self.skipTest("no game executables on this machine")
        self.assertEqual(len(BUILDS), seen, "every listed build was read")


if __name__ == "__main__":
    unittest.main()
