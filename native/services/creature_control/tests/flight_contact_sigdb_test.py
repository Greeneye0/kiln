#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The collider sweep's place for a flight's own body, and its hit records (docs/re/flight-body.md), on every measured
executable.

python3 -I native/services/creature_control/tests/flight_contact_sigdb_test.py

The place is found exactly once where it is supported, holds whole instructions with nothing jumping past its first one,
and the frame offsets and record fields are the ones the code around it uses. On the two oldest builds both features are
off. It reads files only; nothing is launched or written. Without any game executable it is skipped; with them, every
listed build must be there.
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
OLD = ("server-26430253", "client-26430625")
BUILDS = OLD + ("server-27054986", "server-27094742", "server-27235125", "server-27410843",
                "client-27054636", "client-27063612", "client-27093864", "client-27234833", "client-27410447")
FEATURES = ("creature_flight.body_sweep", "creature_flight.contact_hits")
SWEEP, HITS = "creature-flight/BodySweep", "world/RiderContactSweep"
P = "creature-flight/"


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


class FlightContactSigdb(unittest.TestCase):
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
                if build in OLD:
                    for feature in FEATURES:
                        self.assertFalse(features.get(feature), f"{build}: {feature}")
                    continue
                for feature in FEATURES:
                    self.assertTrue(features.get(feature), f"{build}: {feature}: " + str(
                        {n: r for n, r in {**symbols, **constants}.items() if not r.get("ok")}))
                self.check(image, symbols, {n: r["value"] for n, r in constants.items()})
        if not seen:
            self.skipTest("no game executables on this machine")
        self.assertEqual(len(BUILDS), seen, "every listed build was read")

    def check(self, image, symbols, c):
        at, hits = symbols[SWEEP]["rva"], symbols[HITS]["rva"]
        code = lambda start, size: bytes(image.img[start:start + size])  # noqa: E731
        self.assertEqual(0xCF, hits - at, "the search between the two places")
        # The hook takes whole instructions, and the ways that meet here jump to the first of them.
        self.assertEqual(b"\xeb\x02\xb2\x01", code(at - 4, 4))
        self.assertEqual({"capsule": 0x40, "poses": 0x140},
                         {n: c[P + "sweep." + n] for n in ("capsule", "poses")})
        self.assertEqual({"fraction": 0x4C, "fraction_set": 0x50, "normal": 0x18, "position": 0xC, "voxel": 0x64,
                          "voxel_set": 0x65},
                         {n: c[P + "hit." + n] for n in ("fraction", "fraction_set", "normal", "position", "voxel",
                                                         "voxel_set")})
        self.assertEqual((104, 4), (c["queries/hit.stride"], c["queries/hit.entity"]))
        # The builder in front of the place writes the capsule's fields at the offsets the constants name.
        before = code(at - 0x2C4, 0x2C4)
        capsule = c[P + "sweep.capsule"]

        def stored(offset):  # movss / movsd / movlps [rbp + disp], xmm
            disp = struct.pack("<i", offset)
            return [i for i in range(len(before) - 4) if before[i:i + 4] == disp and before[i - 1] & 0xC7 == 0x85]

        for name in ("radius", "length"):
            self.assertTrue(stored(capsule + c[P + "capsule." + name]), name)
        # Both poses: a rotation of one at +16, the start one pose after the end.
        poses = c[P + "sweep.poses"]
        for offset in (poses, poses + c[P + "pose.rotation"], poses + c[P + "pose.bytes"],
                       poses + c[P + "pose.bytes"] + c[P + "pose.rotation"]):
            self.assertTrue(stored(offset), hex(offset))
        # Behind the place r15 is read three times: the two masks and, aligned, the centre in the hit filter.
        self.assertEqual(b"\x45\x8b\x4f\x20", code(at + 0x3A, 4))
        self.assertEqual(b"\x41\x0f\x28\x0f", code(hits + 0x7D, 4))


if __name__ == "__main__":
    unittest.main()
