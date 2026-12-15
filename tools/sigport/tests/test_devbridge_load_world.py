# SPDX-License-Identifier: MIT
"""The dev bridge's load_world (native/spikes/devbridge) against its sigdb: every constant the C++ asks for is declared and
pinned by the one qualification, the command posters carry their id byte in their patterns, and (with the exe) every
number is what the game's own code says. Read-only; never runs a game binary.

    python3 -m unittest tools/sigport/tests/test_devbridge_load_world -v
    KILN_LOADWORLD_CLIENT_EXE=<enshrouded.exe from either measured build> python3 -m unittest ...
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
from sigdb_check import Pdata, Resolver, operand_value, parse

ROOT = Path(__file__).resolve().parents[3]
SPIKE = ROOT / "native/spikes/devbridge/src"
FEATURE = "devbridge.load_world"
# The layout and command IDs agree on both clients. The posters moved, including the forbidden one.
BUILDS = {
    "598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6": 27234833,
    "189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478": 27410447,
}
POSTER_RVAS = {
    27234833: {"PostSelectCharacter": 0xD8C2D0, "PostSelectWorld": 0xD8C600, "PostSessionArea": 0xD8C420,
               "PostStart": 0xD89930, "DeleteWorld": 0xD885F0},
    27410447: {"PostSelectCharacter": 0xD8C3A0, "PostSelectWorld": 0xD8C6D0, "PostSessionArea": 0xD8C4F0,
               "PostStart": 0xD89A00, "DeleteWorld": 0xD886C0},
}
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
POSTERS = {"PostSelectCharacter": "11", "PostSelectWorld": "17", "PostSessionArea": "2B", "PostStart": "2C"}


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
        self.assertCountEqual(BUILDS.items(), [(b["exe_sha256"], b["steam_build"]) for b in builds])
        for b in builds:
            self.assertEqual(EXPECTED, b["constants"], b["steam_build"])
        self.assertEqual("client", feature["qualification"]["side"])
        self.assertEqual("static", feature["qualification"]["level"])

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
        for name, ident in POSTERS.items():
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
    @classmethod
    def setUpClass(cls):
        exe = os.environ.get("KILN_LOADWORLD_CLIENT_EXE")
        if not exe:
            raise unittest.SkipTest("set KILN_LOADWORLD_CLIENT_EXE to client 27234833 or 27410447")
        sha = hashlib.sha256(Path(exe).read_bytes()).hexdigest()
        if sha not in BUILDS:
            raise AssertionError(f"unmeasured client {sha}")
        cls.rvas = POSTER_RVAS[BUILDS[sha]]
        cls.image = Image(exe)
        cls.symbols, cls.constants, cls.features = Resolver(cls.image, merged(ROOT / "sigdb/symbols/client.json")).run()

    def test_every_number_is_what_the_code_says(self):
        self.assertTrue(self.features[FEATURE])
        for name, value in EXPECTED.items():
            self.assertTrue(self.constants[name]["ok"], name)
            self.assertEqual(value, self.constants[name]["value"], name)

    def test_the_posters_are_where_the_notes_say_and_the_id_site_is_the_id_byte(self):
        for name, ident in POSTERS.items():
            rva = self.rvas[name]
            self.assertEqual(rva, self.symbols["emf/" + name]["rva"], name)
            site = self.symbols[f"menu/{name}.id"]["rva"]
            self.assertTrue(rva < site <= rva + 0x200, name)
            self.assertEqual(int(ident, 16), self.image.img[site], name)

    def test_each_poster_pattern_is_unique_and_a_loose_id_is_not(self):
        symbols = merged(ROOT / "sigdb/symbols/client.json")["symbols"]
        for name in POSTERS:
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
        self.assertEqual([self.rvas["DeleteWorld"]], found)
        self.assertFalse(set(found) & entries)

    def test_pregame_dispatch_keeps_selection_and_deletion_separate(self):
        # Follow the command byte through the game's two-stage switch. Verify what consumes
        # the posted IDs independently of the functions that put them on the queue.
        img = self.image.img
        patterns = definitions()["symbols"]

        def probe(name):
            pattern = patterns["@menu/" + name]["find"][0]["pattern"]
            hit, = parse(pattern)[0].finditer(self.image.text)
            return self.image.text_va + hit.start()

        mode = probe("PregameCommand.mode")
        switch = Pdata(self.image).begin(mode)
        self.assertIsNotNone(switch)
        self.assertEqual(img[switch - 23:switch - 14], bytes.fromhex("0F B6 02 48 8B F2 83 C0 FE"))
        self.assertEqual(img[switch + 17:switch + 22], bytes.fromhex("41 0F B6 84 02"))
        self.assertEqual(img[switch + 26:switch + 30], bytes.fromhex("45 8B 84 82"))
        cases = operand_value(self.image, switch + 22, "d32")
        targets = operand_value(self.image, switch + 30, "d32")

        def handler(cmd):
            index = img[cases + self.constants["menu/cmd." + cmd]["value"] - 2]
            return operand_value(self.image, targets + 4 * index, "d32")

        def callee(at):
            self.assertEqual(img[at], 0xE8)
            return operand_value(self.image, at + 1, "rel32")

        self.assertEqual(callee(handler("select_character") + 19), probe("SelectCharacter.layout"))
        self.assertEqual(callee(handler("select_world") + 11), probe("SelectWorld.layout"))
        self.assertEqual(callee(handler("select_world") + 31), probe("PlayWorld.layout"))
        self.assertEqual(handler("session_area"), mode)
        posted = {handler(cmd) for cmd in ("select_character", "select_world", "session_area", "start")}
        self.assertEqual(len(posted), 4)
        self.assertNotIn(handler("delete_world"), posted)


if __name__ == "__main__":
    unittest.main()
