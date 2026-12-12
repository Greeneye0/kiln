# SPDX-License-Identifier: MIT
"""The dev bridge's load_world (native/spikes/devbridge) against its sigdb: every constant the C++ asks for is declared and
pinned by the one qualification, the command posters carry their id byte in their patterns, and (with the exe) every
number is what the game's own code says. Read-only; never runs a game binary.

    python3 -m unittest tools/sigport/tests/test_devbridge_load_world -v
    KILN_LOADWORLD_CLIENT_EXE=<enshrouded.exe 27234833> python3 -m unittest ...   # also scans the exe
"""
import hashlib
import json
import os
import re
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from peimg import Image
from sides import merged
from sigdb_check import Resolver

ROOT = Path(__file__).resolve().parents[3]
SPIKE = ROOT / "native/spikes/devbridge/src"
SHA = "598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6"
FEATURE = "devbridge.load_world"
# what the game's own code says on client 27234833 (statically read; the live run is the owner's)
EXPECTED = {
    "menu/pregame.game_app": 0x28, "menu/pregame.save2": 0x140, "menu/ui.data": 0xD0, "menu/ui.command_queue": 0x34320,
    "menu/queue.count": 0x10, "menu/app.mode": 0x35608, "menu/app.session_name": 0x35648, "menu/app.play_slot": 0x356B8,
    "menu/app.play_slot_set": 0x356BA, "menu/app.adventure": 0x358D0, "menu/world.list_job": 0x9C0,
    "menu/world.list_state": 0x9C4, "menu/world.records": 0x9D0, "menu/world.storage_stride": 0xFA0,
    "menu/world.record_size": 0x190, "menu/world.record_name": 0x58, "menu/character.list_job": 0x2AC8,
    "menu/character.records": 0x2AD8, "menu/character.storage_stride": 0x5600, "menu/character.record_size": 0x560,
    "menu/character.record_name": 0x10, "menu/save2.selected_world": 0x7024B, "menu/save2.selected_world_valid": 0x7024D,
    "menu/save2.selected_character": 0x7024E, "menu/save2.selected_character_valid": 0x70250,
    "menu/cmd.select_character": 0x11, "menu/cmd.select_world": 0x17, "menu/cmd.session_area": 0x2B,
    "menu/cmd.start": 0x2C, "menu/cmd.delete_world": 0x1A,
}
POSTERS = {"PostSelectCharacter": ("11", 0xD8C2D0), "PostSelectWorld": ("17", 0xD8C600),
           "PostSessionArea": ("2B", 0xD8C420), "PostStart": ("2C", 0xD89930)}


def definitions():
    return json.loads((ROOT / "sigdb/symbols/client.d/menu-start.json").read_text())


def cpp_constant_names():
    """The sigdb names menu_wire.cpp asks for: every "menu/..." string literal."""
    return set(re.findall(r'"(menu/[A-Za-z0-9_.]+)"', (SPIKE / "menu_wire.cpp").read_text()))


class Definitions(unittest.TestCase):
    def test_the_cpp_asks_for_exactly_the_constants_sigdb_declares_and_pins(self):
        declared = set(definitions()["constants"])
        self.assertEqual(declared, cpp_constant_names())
        self.assertEqual(set(EXPECTED), declared)
        feature = definitions()["features"][FEATURE]
        self.assertEqual(declared, set(feature["constants"]))
        builds = feature["qualification"]["builds"]
        self.assertEqual([SHA], [b["exe_sha256"] for b in builds])  # 27234833 only; 27093864 stays unlisted
        self.assertEqual(27234833, builds[0]["steam_build"])
        self.assertEqual(EXPECTED, builds[0]["constants"])
        self.assertEqual("client", feature["qualification"]["side"])

    def test_the_cpp_asks_for_the_feature_by_one_whole_literal(self):
        text = "".join(p.read_text() for p in SPIKE.glob("*.[ch]*"))
        self.assertIn('"qualified/%s"' % FEATURE, text)

    def test_no_command_id_or_offset_is_written_in_the_cpp(self):
        for name in ("menu_wire.cpp", "game_menu.cpp", "game_seh.cpp"):
            code = re.sub(r"//[^\n]*", "", (SPIKE / name).read_text())
            code = re.sub(r'"(?:[^"\\]|\\.)*"', '""', code)
            for number in re.findall(r"\b0[xX][0-9A-Fa-f]{2,}\b", code):
                self.assertIn(int(number, 16), (0xFF, 0xFFFFFFFF, 0x200), f"{name}: {number}")

    def test_the_four_posters_carry_their_id_byte(self):
        symbols = merged(ROOT / "sigdb/symbols/client.json")["symbols"]
        for name, (ident, _rva) in POSTERS.items():
            pattern = symbols["emf/" + name]["find"][0]["pattern"]
            self.assertNotIn("??", pattern.split()[-2:])
            self.assertTrue(pattern.upper().endswith(ident) or pattern.upper().endswith(ident + " 00"), name)

    def test_the_four_posters_are_filled_in_emf_json_only(self):
        emf = json.loads((ROOT / "sigdb/symbols/client.d/emf.json").read_text())["symbols"]
        for name in POSTERS:
            self.assertIn("emf/" + name, emf)
            self.assertNotIn("emf/" + name, definitions()["symbols"])

    def test_the_feature_lists_every_symbol_the_cpp_resolves(self):
        listed = set(definitions()["features"][FEATURE]["symbols"])
        source = (SPIKE / "game_menu.cpp").read_text()
        for name in re.findall(r'"((?:emf|menu)/[A-Za-z0-9_.]+)"', source):
            if name in cpp_constant_names():
                continue
            self.assertIn(name, listed, name)


class OnTheExe(unittest.TestCase):
    def setUp(self):
        exe = os.environ.get("KILN_LOADWORLD_CLIENT_EXE")
        if not exe:
            self.skipTest("set KILN_LOADWORLD_CLIENT_EXE to the client 27234833 exe")
        self.assertEqual(SHA, hashlib.sha256(Path(exe).read_bytes()).hexdigest())
        self.image = Image(exe)
        self.symbols, self.constants, self.features = Resolver(self.image, merged(ROOT / "sigdb/symbols/client.json")).run()

    def test_every_number_is_what_the_code_says(self):
        self.assertTrue(self.features[FEATURE])
        for name, value in EXPECTED.items():
            self.assertTrue(self.constants[name]["ok"], name)
            self.assertEqual(value, self.constants[name]["value"], name)

    def test_the_posters_are_where_the_notes_say_and_the_id_site_is_the_id_byte(self):
        for name, (ident, rva) in POSTERS.items():
            self.assertEqual(rva, self.symbols["emf/" + name]["rva"], name)
            site = self.symbols[f"menu/{name}.id"]["rva"]
            self.assertTrue(rva < site <= rva + 0x200, name)
            self.assertEqual(int(ident, 16), self.image.img[site], name)

    def test_each_poster_pattern_is_unique_and_a_loose_id_is_not(self):
        symbols = merged(ROOT / "sigdb/symbols/client.json")["symbols"]
        for name, (ident, _rva) in POSTERS.items():
            tokens = symbols["emf/" + name]["find"][0]["pattern"].split()
            at = len(tokens) - (2 if tokens[-1] == "00" else 1)
            self.assertEqual(1, len(self.image.find(" ".join(tokens), 5)), name)
            loose = tokens[:at] + ["??"] + tokens[at + 1:]
            self.assertGreater(len(self.image.find(" ".join(loose), 100)), 1, name)

    def test_the_delete_poster_is_not_one_of_the_four(self):
        entries = {self.symbols["emf/" + n]["rva"] for n in POSTERS}
        tokens = merged(ROOT / "sigdb/symbols/client.json")["symbols"]["emf/PostSelectWorld"]["find"][0]["pattern"].split()
        tokens[-2] = "%02X" % EXPECTED["menu/cmd.delete_world"]
        found = self.image.find(" ".join(tokens), 5)
        self.assertEqual([0xD885F0], found)
        self.assertFalse(set(found) & entries)


if __name__ == "__main__":
    unittest.main()
