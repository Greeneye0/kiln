#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""A mod's body parts on the figure of the game's own character preview (visuals.preview_parts) on every measured client.

python3 -I native/services/visuals/tests/preview_parts_sigdb_test.py [--bin-dir <dir>]

Verifies sigdb/symbols/client.d/preview-parts.json:
  - the feature is on, with the offsets the reverse engineering read (docs/re/building.md 3.2.5)
  - PresetFind, which the call for the figure's records looks the preset up with, is the one captured there, and the return
    address of the player's own page follows a call to that function
  - a flipped byte at any of the places turns the feature off
Static in-memory PE inspection only (nothing launched or written).
"""
import copy
import hashlib
import os
import sys
import unittest
from pathlib import Path

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools" / "sigport"))
from peimg import Image  # noqa: E402
from sides import merged  # noqa: E402
from sigdb_check import Resolver, parse  # noqa: E402

FEATURE = "visuals.preview_parts"
OWN = ("@preview/AppearancePrefix.preset", "@preview/AppearancePrefix.preset_items", "@preview/PresetFind.records",
       "preview/LocalPrefixReturn", "@preview/Update.options_local", "@preview/Update.slots")
CLIENTS = {
    "5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77": 26430625,
    "9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c": 27054636,
    "20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d": 27063612,
    "12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33": 27093864,
    "598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6": 27234833,
    "189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478": 27410447,
}
WANT = {
    "preview/setup.preset": 0x8, "preview/setup.hair": 0xC, "preview/setup.beard": 0x10,
    "preview/preset.head": 0x1C8, "preview/preset.hair": 0x1CC, "preview/preset.beard": 0x1D0, "preview/preset.id": 0x1A8,
    "preview/preset.stride": 0x214, "preview/presets.list": 0x20,
    "preview/update.options": 0x160, "preview/options.valid": 0x8D0, "preview/update.hide": 0xA2C, "preview/update.blend": 0xA28,
    "preview/update.hair_color": 0xA10, "preview/update.beard_color": 0xA14, "preview/update.turn": 0xA1C,
    "preview/figure.slots": 0x102, "preview/figure.slot_guid": 0xFA, "preview/figure.slot_handle": 0xA, "preview/figure.slot_stride": 0x28,
}
NO_CREATOR = 26430625  # its creator and barber are others: the feature is off there, as character_editor.ui's is


def bin_dir():
    if "--bin-dir" in sys.argv:
        at = sys.argv.index("--bin-dir")
        chosen = Path(sys.argv[at + 1])
        del sys.argv[at:at + 2]
        return chosen
    if "KILN_GAME_EXES" in os.environ:
        return Path(os.environ["KILN_GAME_EXES"])
    return Path.home() / "kiln-runner/game-exes/sfi-binaries"


BINS = bin_dir()


def subdoc(doc):
    feature = doc["features"][FEATURE]

    def captured_by(*names):  # the symbols whose patterns read these constants or name these functions
        return [name for name, symbol in doc["symbols"].items()
                if any("{%s:" % n in f.get("pattern", "") for f in symbol["find"] for n in names)]

    symbols, seen = {}, set()
    pending = [*feature["symbols"], "preview/PresetFind", *captured_by(*feature["constants"])]
    while pending:
        name = pending.pop()
        if name in seen:
            continue
        seen.add(name)
        if name not in doc["symbols"]:
            pending += captured_by(name)
            continue
        symbols[name] = doc["symbols"][name]
        pending += [f["scope"]["symbol"] for f in doc["symbols"][name]["find"] if "scope" in f]
    constants = {n: doc["constants"].get(n, {}) for n in (*WANT, *doc["features"][FEATURE]["constants"])}
    return {"symbols": symbols, "constants": constants, "features": {FEATURE: doc["features"][FEATURE]}}


def flip_byte(image, rva):
    raw = bytearray(image.img)
    raw[rva] ^= 0xFF
    out = copy.copy(image)
    out.img = bytes(raw)
    tva, vsz = out.sections[".text"]
    out.text = out.img[tva:tva + vsz]
    return out


def client_case(steam, path):
    class PreviewParts(unittest.TestCase):
        @classmethod
        def setUpClass(cls):
            cls.image = Image(path)
            cls.doc = subdoc(merged(ROOT / "sigdb/symbols/client.json"))
            cls.resolver = Resolver(cls.image, cls.doc)
            cls.symbols, cls.constants, cls.features = cls.resolver.run()

        def site(self, name, which=0):
            rx, _, _ = parse(self.doc["symbols"][name]["find"][which]["pattern"])
            scope = self.symbols[self.doc["symbols"][name]["find"][which]["scope"]["symbol"]]
            at = scope if isinstance(scope, int) else scope["rva"]
            hits = self.resolver.scan(rx, at, at + self.doc["symbols"][name]["find"][which]["scope"]["size"])
            self.assertEqual(len(hits), 1, f"client-{steam}: {name} hit count")
            return hits[0]

        def missing(self):
            return [(n, r.get("error")) for part in (self.symbols, self.constants) for n, r in part.items() if not r.get("ok")]

        def test_the_feature_and_its_offsets(self):
            if steam == NO_CREATOR:
                self.assertFalse(self.features.get(FEATURE))
                self.assertEqual({n for n, _ in self.missing() if n in self.doc["features"][FEATURE]["symbols"]},
                                 {"ui/CharSelAppearancePrefixRet", "ui/BarberAppearancePrefixRet"})
                return
            self.assertTrue(self.features.get(FEATURE), f"client-{steam}: {FEATURE} off: {self.missing()}")
            got = {name: self.constants[name].get("value") for name in WANT}
            self.assertEqual(got, WANT, f"client-{steam}")

        def test_the_own_pages_call(self):
            at = self.site("preview/LocalPrefixReturn")
            call = at + 15
            self.assertEqual(self.image.img[call], 0xE8)
            back = self.symbols["preview/LocalPrefixReturn"]
            self.assertEqual(back if isinstance(back, int) else back["rva"], call + 5)

        def test_a_changed_byte_turns_it_off(self):
            if steam == NO_CREATOR:
                self.skipTest("off there anyway")
            self.assertTrue(self.features.get(FEATURE), f"client-{steam}: {FEATURE} off: {self.missing()}")
            for name in OWN:
                for which in range(len(self.doc["symbols"][name]["find"])):
                    _, _, features = Resolver(flip_byte(self.image, self.site(name, which)), self.doc).run()
                    self.assertFalse(features.get(FEATURE), f"client-{steam}: flipping {name} {which} left {FEATURE} on")

    PreviewParts.__name__ = PreviewParts.__qualname__ = f"PreviewPartsSigdb_client_{steam}"
    return PreviewParts


def load_tests(loader, tests, pattern):
    suite = unittest.TestSuite()
    found = 0
    for want_sha, steam in CLIENTS.items():
        path = BINS / f"client-{steam}/enshrouded.exe"
        if not path.is_file():
            continue
        sha = hashlib.sha256(path.read_bytes()).hexdigest()
        assert sha == want_sha, f"{path}: sha mismatch {sha} != {want_sha}"
        suite.addTests(loader.loadTestsFromTestCase(client_case(steam, path)))
        found += 1
    if found == 0:
        raise unittest.SkipTest("no measured game binaries present")
    return suite


if __name__ == "__main__":
    unittest.main(verbosity=2)
