# SPDX-License-Identifier: MIT
"""Read-only exact-build checks for the two stock flying velocity stores."""

import hashlib
import json
import os
from pathlib import Path
import struct
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from peimg import Image
from sigdb_check import Resolver

ROOT = Path(__file__).resolve().parents[3]
FRAGMENT = ROOT / "sigdb/symbols/server.d/creature-flight.json"
FEATURE = "creature_flight.velocity_stores"
STEP = "creature-flight/FlyingStep"
ACTIVE = "creature-flight/ActiveVelocityStore"
NEUTRAL = "creature-flight/NeutralVelocityStore"
WRITE = "creature-flight/WriteVelocityRecord"

EXES = {
    "server": {
        "d6037fd60049a7f4a596f8d5015441e27ffa8d607893ed57231d8cb1c08a3605": (0x1D4870, 0x1D53FC, 0x1D52FA, 0xE4990),
        "41bef0566eefafc2c40e44d40d3c95249c718958f11a4677980a063e9fa35ea3": (0x1D4860, 0x1D53EC, 0x1D52EA, 0xE4980),
    },
    "client": {
        "20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d": (0x436F40, 0x437ACC, 0x4379CA, 0x327BD0),
        "598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6": (0x4371D0, 0x437D5C, 0x437C5A, 0x327DF0),
    },
}


class CreatureFlightDefinitions(unittest.TestCase):
    def test_pair_is_independently_gated(self):
        data = json.loads(FRAGMENT.read_text())
        self.assertEqual({FEATURE}, data["features"].keys())
        self.assertEqual({STEP, ACTIVE, NEUTRAL, WRITE}, set(data["features"][FEATURE]["symbols"]))
        for name in (ACTIVE, NEUTRAL):
            self.assertEqual(STEP, data["symbols"][name]["find"][0]["scope"]["symbol"])

    def check_binary(self, side):
        path = os.environ.get(f"KILN_FLIGHT_{side.upper()}_EXE")
        if not path:
            self.skipTest(f"KILN_FLIGHT_{side.upper()}_EXE is required for this check")
        image = Image(path)
        sha = hashlib.sha256(Path(path).read_bytes()).hexdigest()
        self.assertIn(sha, EXES[side], f"unexpected {side} sha256 {sha}")
        addresses = EXES[side][sha]
        data = json.loads(FRAGMENT.read_text())
        symbols, constants, features = Resolver(image, data).run()
        self.assertTrue(features[FEATURE])
        for name, expected in zip((STEP, ACTIVE, NEUTRAL, WRITE), addresses):
            self.assertEqual(expected, symbols[name]["rva"], name)
        for name, expected in (("template", 8), ("dynamic", 0xC8), ("velocity", 0x158)):
            self.assertEqual(expected, constants[f"creature-flight/iterator.{name}"]["value"])
        for name in (ACTIVE, NEUTRAL):
            at = symbols[name]["rva"]
            self.assertEqual(image.img[at:at + 7], bytes.fromhex("f2 0f 11 30 89 58 08"))
            self.assertEqual(image.img[at - 5], 0xE8)
            self.assertEqual(at + struct.unpack_from("<i", image.img, at - 4)[0], addresses[3])
        # Re-resolve after damaging one mapping only on an in-memory image. The other path still resolves.
        original = image.img
        for broken, independent in ((ACTIVE, NEUTRAL), (NEUTRAL, ACTIVE)):
            at = symbols[broken]["rva"]
            image.img = original[:at] + b"\xcc" + original[at + 1:]
            damaged, _, availability = Resolver(image, data).run()
            self.assertFalse(availability[FEATURE])
            self.assertFalse(damaged[broken]["ok"])
            self.assertTrue(damaged[independent]["ok"])

    def test_server_build(self):
        self.check_binary("server")

    def test_client_build(self):
        self.check_binary("client")


if __name__ == "__main__":
    unittest.main()
