# SPDX-License-Identifier: MIT
"""Read-only exact-build checks for the size of the player's own map pins (GitHub issue 330; sigdb feature
markers.map_pin_size in sigdb/symbols/client.d/markers.json; docs/re/map.md "The size of the player's own pins"). These
tests never execute a game binary.

The checks pin what Kiln.Map.MapPinSize rests on, in every client build the feature is qualified on: the map's pin draw
keeps the caller's draw item in rbx and loads its size (+0x40) once in the whole function; the game's custom-pin copier
marks a player pin's entry with the byte after its custom-pin handle; the game's map list append clears that byte, so an
entry the game appends for any other marker does not carry it.

    KILN_MARKERS_CLIENT_EXE=<read-only copy of a qualified client's enshrouded.exe> \\
        python3 -I -m unittest discover -s tools/sigport/tests -p test_markers_map_pin_size.py
"""
import hashlib
import json
import os
from pathlib import Path
import struct
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from peimg import Image
from sides import merged
from sigdb_check import Resolver

ROOT = Path(__file__).resolve().parents[3]
ENV = "KILN_MARKERS_CLIENT_EXE"
FRAGMENT = ROOT / "sigdb/symbols/client.d/markers.json"
FEATURE = "markers.map_pin_size"
BUILDS = (26430625, 27054636, 27063612, 27093864, 27234833, 27410447)
CONSTANTS = {"markers/entry.own_pin": 0x88, "markers/item.size": 0x40, "markers/entry.size": 0xA0}


class PinSizeDefinitions(unittest.TestCase):
    """What needs no exe: the fragment's shape, the composition and the qualification."""

    def test_the_feature_names_its_guards_and_constants(self):
        doc = json.loads(FRAGMENT.read_text())
        feature = doc["features"][FEATURE]
        self.assertEqual(sorted(["markers/MapIconDraw", "@markers/CanvasItem.draw", "@markers/MapIconDraw.size",
                                 "@markers/CustomPins.own"]), sorted(feature["symbols"]))
        self.assertEqual(sorted(CONSTANTS), sorted(feature["constants"]))
        self.assertEqual(2, doc["constants"]["markers/entry.own_pin"]["min_votes"])
        own_pattern = doc["symbols"]["@markers/CustomPins.own"]["find"][0]["pattern"]
        self.assertEqual(2, own_pattern.count("{markers/entry.own_pin:d32}"))

    def test_every_measured_client_is_qualified_with_its_values(self):
        builds = json.loads(FRAGMENT.read_text())["features"][FEATURE]["qualification"]["builds"]
        self.assertEqual(sorted(BUILDS), sorted(b["steam_build"] for b in builds))
        for b in builds:
            self.assertEqual(CONSTANTS, b["constants"], b["steam_build"])

    def test_the_server_composition_has_no_pin_size(self):
        self.assertIn(FEATURE, merged(ROOT / "sigdb/symbols/client.json")["features"])
        self.assertNotIn(FEATURE, merged(ROOT / "sigdb/symbols/server.json").get("features", {}))


class PinSizeSignatures(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        exe = os.environ.get(ENV)
        if not exe:
            raise unittest.SkipTest(f"set {ENV} to a read-only copy of a qualified client's enshrouded.exe")
        cls.exe = Path(exe)
        cls.image = Image(cls.exe)
        cls.resolver = Resolver(cls.image, merged(ROOT / "sigdb/symbols/client.json"))
        cls.syms, cls.consts, cls.features = cls.resolver.run()

    def one(self, name):
        """the one place a symbol's pattern matches (the pattern without its captures' bytes)"""
        pattern = merged(ROOT / "sigdb/symbols/client.json")["symbols"][name]["find"][0]["pattern"]
        widths = {"d8": 1, "d32": 4, "rel32": 4}
        plain = " ".join(" ".join(["??"] * widths[t[1:-1].rsplit(":", 1)[1]]) if t.startswith("{") else t
                         for t in pattern.split())
        hits = self.image.find(plain)
        self.assertEqual(1, len(hits), name)
        return hits[0]

    def function(self, rva):
        """(start, end) of the function at rva with every unwind chunk chained to it (.pdata)"""
        va, size = self.image.sections[".pdata"]
        rows = [struct.unpack_from("<III", self.image.img, va + i) for i in range(0, size - size % 12, 12)]

        def primary(begin, unwind):
            while self.image.img[unwind] >> 3 & 4:
                count = self.image.img[unwind + 2]
                begin, _, unwind = struct.unpack_from("<III", self.image.img, unwind + 4 + (count + 1 & ~1) * 2)
            return begin

        ends = [end for begin, end, unwind in rows if begin and primary(begin, unwind) == rva]
        self.assertTrue(ends)
        return rva, max(ends)

    def test_the_build_is_qualified_and_the_feature_resolves(self):
        sha = hashlib.sha256(self.exe.read_bytes()).hexdigest()
        builds = json.loads(FRAGMENT.read_text())["features"][FEATURE]["qualification"]["builds"]
        self.assertIn(sha, [b["exe_sha256"] for b in builds])
        self.assertTrue(self.features.get(FEATURE))
        for name, value in CONSTANTS.items():
            self.assertEqual(value, self.consts[name]["value"], name)

    def test_the_draw_loads_the_items_size_once(self):
        start, end = self.function(self.syms["markers/MapIconDraw"]["rva"])
        code = self.image.img[start:end]
        self.assertIn(bytes.fromhex("49 8b d8"), code[:0x30])   # mov rbx, r8: the draw item
        load = bytes.fromhex("f3 44 0f 10 43 40")               # movss xmm8, [rbx+0x40]
        self.assertEqual(1, code.count(load))
        self.assertEqual(self.one("@markers/MapIconDraw.size") + 4, start + code.index(load))

    def test_the_player_pin_copier_marks_the_byte_after_the_handle(self):
        at = self.one("@markers/CustomPins.own")
        code = self.image.img[at:at + 30]
        self.assertEqual(bytes.fromhex("45 38 b8 88 00 00 00"), code[6:13])       # cmp [entry+0x88], 0
        self.assertEqual(bytes.fromhex("41 c6 80 88 00 00 00 01"), code[15:23])   # mov byte [entry+0x88], 1
        self.assertEqual(bytes.fromhex("41 89 80 84 00 00 00"), code[23:30])      # mov [entry+0x84], handle

    def test_the_games_append_clears_the_byte(self):
        at = self.one("@markers/Append.label")
        self.assertIn(bytes.fromhex("88 88 88 00 00 00"), self.image.img[at - 0x80:at + 0x80])  # mov [rax+0x88], cl


if __name__ == "__main__":
    unittest.main()
