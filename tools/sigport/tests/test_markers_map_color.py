# SPDX-License-Identifier: MIT
"""Read-only exact-build checks for kiln.markers' map pin colours (GitHub issue 162; sigdb feature markers.map_pin_color
in sigdb/symbols/client.d/markers.json; docs/re/map.md "The pin colour"). These tests never execute a
game binary.

A Map marker's Rgba becomes the nearest of the game's 8 custom-marker colours: kiln.markers writes that colour's scheme
byte at +0x80 of its own map entries, the byte the game's custom-pin copier fills from a player pin's registry colour.
The checks pin what that rests on in client 26430625: the map canvas draws each layer item through one function, which
for a custom-pin type (and only for one) reads the entry's colour byte from the slot and looks it up in the UI bundle's
8 colour schemes (the pin's base in baseColor, its icon in iconColor; a byte not in the table draws a black base); the
type is the one the layer kept, the entry the slot's live bytes.

    KILN_MARKERS_CLIENT_EXE=<read-only copy of enshrouded.exe 26430625> \\
        python3 -I -m unittest discover -s tools/sigport/tests -p test_markers_map_color.py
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
SHA = "5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77"  # client 26430625
FRAGMENT = ROOT / "sigdb/symbols/client.d/markers.json"
FEATURE = "markers.map_pin_color"
# client 26430625
ICON_DRAW = 0xD7A4C0      # void(canvas, const MapEntry* entry, const ItemDraw* item): one marker-layer item on the map
CANVAS_ITEM = 0xC34650    # the canvas's item draw: (canvas, ItemDraw*), the item's entry at +8, its kept type at +0x10
ITEM_DRAW = 0xB20A40      # a layer item's draw state (out, canvas, entry, kept type): entry at +8, type at +0x10
CUSTOM_PINS = 0x3087F0    # custom_map_markers_ui: the player's pins into the custom-pin list
CANVAS = 0xC36070         # the map canvas


class MapColorDefinitions(unittest.TestCase):
    """What needs no exe: the fragment's shape and the composition."""

    def test_the_feature_names_its_guards_and_the_colour_constants(self):
        doc = json.loads(FRAGMENT.read_text())
        self.assertEqual("client", doc["side"])
        self.assertEqual("server.d/markers.json", doc["extends"])  # client overlay extending server.d/markers.json
        feature = doc["features"][FEATURE]
        self.assertEqual(sorted(["markers/MapIconDraw", "@markers/CanvasItem.draw", "@markers/MapIconDraw.color",
                                 "@markers/CustomPins.color"]), sorted(feature["symbols"]))
        self.assertEqual(["markers/entry.color", "markers/pin_colors.count"], sorted(feature["constants"]))
        # the colour byte is captured twice, from the game's reader and from its writer, and both must agree
        self.assertEqual(2, doc["constants"]["markers/entry.color"]["min_votes"])

    def test_the_feature_is_in_the_client_composition_with_the_map_list(self):
        doc = merged(ROOT / "sigdb/symbols/client.json")
        self.assertIn(FEATURE, doc["features"])
        self.assertIn("markers.client_map", doc["features"])

    def test_the_server_composition_has_no_pin_colour(self):
        doc = merged(ROOT / "sigdb/symbols/server.json")
        self.assertNotIn(FEATURE, doc.get("features", {}))


class MapColorSignatures(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        exe = os.environ.get(ENV)
        if not exe:
            raise unittest.SkipTest(f"set {ENV} to a read-only copy of enshrouded.exe 26430625")
        cls.exe = Path(exe)
        cls.image = Image(cls.exe)
        cls.resolver = Resolver(cls.image, merged(ROOT / "sigdb/symbols/client.json"))
        cls.syms, cls.consts, cls.features = cls.resolver.run()

    def at(self, rva, n):
        return bytes(self.image.img[rva:rva + n])

    def target(self, call):
        self.assertIn(self.image.img[call], (0xE8, 0xE9))
        return call + 5 + struct.unpack_from("<i", self.image.img, call + 1)[0]

    def rel(self, jcc, size):
        """the target of a jcc rel32 (0f 8x) of `size` bytes at `jcc`"""
        return jcc + size + struct.unpack_from("<i", self.image.img, jcc + size - 4)[0]

    def test_exact_build(self):
        self.assertEqual(SHA, hashlib.sha256(self.exe.read_bytes()).hexdigest())

    def test_the_feature_resolves(self):
        self.assertTrue(self.features.get(FEATURE))
        self.assertTrue(self.features.get("markers.client_map"))
        self.assertEqual(0x83761D, self.syms["markers/ListCapacity"]["rva"])
        self.assertEqual(1024, self.consts["markers/list.capacity"]["value"])
        for name, offset in zip(("main", "custom", "labels", "special"), (0x36EA10, 0x396A38, 0x3BEA60, 0x3E6A88)):
            self.assertEqual(offset, self.consts[f"markers/{name}.capacity_offset"]["value"])
        self.assertEqual(ICON_DRAW, self.syms["markers/MapIconDraw"]["rva"])
        self.assertEqual(0x80, self.consts["markers/entry.color"]["value"])
        self.assertEqual(8, self.consts["markers/pin_colors.count"]["value"])
        # apart from every field kiln.markers writes: position +0x10..+0x28, type +0x30, visibility +0x34, the text view
        # +0x50..+0x60 and its hash +0x60..+0x68; the next field is the custom handle at +0x84
        c = self.consts["markers/entry.color"]["value"]
        for name, width in (("position", 16), ("z", 8), ("type", 4), ("visibility", 1), ("label", 16), ("label_hash", 8)):
            off = self.consts[f"markers/entry.{name}"]["value"]
            self.assertTrue(c + 1 <= off or off + width <= c, name)
        self.assertLess(c, self.consts["markers/entry.size"]["value"])

    def test_the_canvas_draws_each_item_from_its_slot_and_its_kept_type(self):
        # the canvas: the layer item {entry, type} into a draw item (entry +8, type +0x10), then the item draw
        self.assertEqual(ITEM_DRAW, self.target(0xC369D6))
        self.assertEqual(CANVAS_ITEM, self.target(0xC36A1F))
        self.assertEqual(bytes.fromhex("4c 89 41 08"), self.at(ITEM_DRAW + 0x70, 4))   # [out+8] = entry
        self.assertEqual(bytes.fromhex("4c 89 4b 10"), self.at(ITEM_DRAW + 0xA2, 4))   # [out+0x10] = the kept type
        # the item draw: rdi = the entry (+8), r15 = the kept type (+0x10), which becomes the draw state's first field
        self.assertEqual(bytes.fromhex("48 8b 7a 08"), self.at(CANVAS_ITEM + 0x1D, 4))
        self.assertEqual(bytes.fromhex("4c 8b 7a 10"), self.at(CANVAS_ITEM + 0x24, 4))
        self.assertEqual(bytes.fromhex("4c 89 7c 24 70"), self.at(0xC34900, 5))
        # and the pin draw with (canvas, entry, the draw state)
        self.assertEqual(bytes.fromhex("4c 8d 44 24 70 48 8b d7 49 8b cd"), self.at(0xC34DF1, 11))
        self.assertEqual(ICON_DRAW, self.target(0xC34DFC))

    def test_only_a_custom_pin_type_reads_the_colour_byte(self):
        # rbx = the draw state, r14 = the entry; [state] is the type; type +0x19 is isCustomMarkerType
        self.assertEqual(bytes.fromhex("49 8b d8"), self.at(ICON_DRAW + 0x1A, 3))
        self.assertEqual(bytes.fromhex("4c 8b f2"), self.at(0xD7A50B, 3))
        self.assertEqual(bytes.fromhex("48 8b 03"), self.at(0xD7A5A2, 3))
        self.assertEqual(bytes.fromhex("40 38 78 19 0f 84"), self.at(0xD7A5FB, 6))
        other = self.rel(0xD7A5FF, 6)
        self.assertEqual(0xD7A7FF, other)
        self.assertEqual(bytes.fromhex("41 0f b6 96 80 00 00 00"), self.at(0xD7A619, 8))  # the custom path: [entry+0x80]
        # the other types' path to the end of the function never reads +0x80 of anything
        end = 0xD7AE91  # the last of its unwind chunks (0xd7ad23..0xd7ae91)
        code = self.at(other, end - other)
        self.assertNotIn(bytes.fromhex("80 00 00 00"), code.replace(bytes.fromhex("c7 85 80 00 00 00"), b""))

    def test_the_byte_is_looked_up_in_the_bundles_eight_schemes(self):
        # UiApp + 0xc8 is the UI bundle (FbUiBundle); its menu.map.customMarkers.colors at +0xef70 (0xea10 + 0x3b0 +
        # 0x1b0), 8 rows of 20 bytes: colorSchemeType u8, baseColor {Color, intensity}, iconColor {Color, intensity}
        self.assertEqual(bytes.fromhex("4c 8b 80 c8 00 00 00 8b c7 49 8d 88 70 ef 00 00"), self.at(0xD7A673, 16))
        self.assertEqual(bytes.fromhex("38 11 74 16 48 ff c0 48 83 c1 14 48 83 f8 08 72 ef"), self.at(0xD7A683, 17))
        # not found: baseColor {0xff000000 (black), 1.0}; found: baseColor (+4) and iconColor (+0xc)
        self.assertEqual(bytes.fromhex("c7 85 b8 01 00 00 00 00 00 ff"), self.at(0xD7A62A, 10))
        self.assertEqual(bytes.fromhex("48 8b 85 b8 01 00 00"), self.at(0xD7A694, 7))
        self.assertEqual(bytes.fromhex("48 8b 41 04 48 8b 49 0c"), self.at(0xD7A69D, 8))
        # the pin's base is drawn with the base colour (the bundle's markerBase texture, +0xf010 = the colours + 0xa0)
        self.assertEqual(bytes.fromhex("48 89 44 24 58 41 0f 10 80 10 f0 00 00"), self.at(0xD7A6EE, 13))
        # the icon with the icon colour (esi), its alpha scaled by the item's fade
        self.assertEqual(bytes.fromhex("8b c6 c7 45 b8 02 02 00 00 c1 e8 18"), self.at(0xD7A750, 12))
        self.assertEqual(bytes.fromhex("81 e6 ff ff ff 00"), self.at(0xD7A7B3, 6))

    def test_the_game_fills_the_byte_from_a_player_pins_colour(self):
        # custom_map_markers_ui: the generation check, then each registry node into the custom-pin list: type (+0x1c ->
        # +0x30), colour (+0x18 -> +0x80), visibility 2
        self.assertEqual(bytes.fromhex("3b 87 f8 e9 36 00"), self.at(CUSTOM_PINS + 0x2A, 6))
        self.assertEqual(bytes.fromhex("8b 43 1c 41 89 40 30 0f b6 43 18 41 88 80 80 00 00 00"), self.at(0x308917, 18))
        self.assertEqual(bytes.fromhex("41 c6 40 34 02"), self.at(0x30894B, 5))
        # the list it writes is the custom-pin cache (+0x396a28), not the normal list Kiln writes (+0x36ea00)
        self.assertEqual(bytes.fromhex("48 8d b7 28 6a 39 00"), self.at(0x308857, 7))

    def test_the_games_append_leaves_the_byte_alone(self):
        # the append (0x302970) clears the text views and the presence bytes +0x88/+0x90/+0x98, not +0x80: a game row in a
        # slot keeps whatever byte was there, which only a custom-pin type reads (no world template has one)
        code = self.at(0x302970, 0x89)
        self.assertIn(bytes.fromhex("88 88 88 00 00 00"), code)
        self.assertNotIn(bytes.fromhex("80 00 00 00"), code)


if __name__ == "__main__":
    unittest.main()
