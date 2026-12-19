# SPDX-License-Identifier: MIT
"""Read-only exact-build checks for the action-bar hold (sigdb feature client.actionbar_input,
sigdb/symbols/client.d/client-actionbar.json; kiln.client.game_input's KILN_GAME_HOLD_ACTIONBAR, Kiln.ToolInput's
Hotbar; docs/re/game-input.md "The action bar's selection"); these tests never execute a game binary.

How the game cycles its action bar (the hotbar): the input sample inside the local input writer zeroes
ClientPlayerInput.clientOnlyPlayerInput.actionbarSelection (keen::ecs::SelectionInput: isAbsolute, selection) and fills it
from the game's mapped actions (previous / next slot as a relative step: the mouse wheel in the default preset; a slot key
as an absolute slot). After the step's input message, the client frame's input action writer reads exactly that field and,
when the slot changes, writes data.actionbarSelectionAction (index, then the version) for the server. kiln.client's
observation point sits after the sample and before the message, so a zero written there is the game's own "no selection
input" for every binding.

    KILN_ACTIONBAR_CLIENT_EXES=<26430625 copy>:...:<27234833 copy>:<27410447 copy> \\
        python3 -I -m unittest tools/sigport/tests/test_client_actionbar_input.py
(any subset, in any order; each is matched to its build by its sha256)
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
from sigdb_check import Resolver, parse

ROOT = Path(__file__).resolve().parents[3]
ENV = "KILN_ACTIONBAR_CLIENT_EXES"
FRAGMENT = ROOT / "sigdb/symbols/client.d/client-actionbar.json"
SERVICE = ROOT / "native/core/src/services/client_game_input_service.cpp"
# build -> (sha256, the selection offset in ClientPlayerInput, the input action writer, its read of the selection, its
# two stores into actionbarSelectionAction (index byte, version dword), the client-only fill, the client frame's calls of
# the input writer / the input message / the input action writer). Static reads of each exe (out/k1-input/evidence-hotbar.txt).
BUILDS = {
    26430625: ("5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77", 0x5A4, 0x3AF670, 0x3AF81E,
               (0x3AF8A8, 0x3AF8B6), 0x247270, (0x87A778, 0x87A810, 0x87A94D)),
    27054636: ("9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c", 0x5AC, 0x3B3F70, 0x3B4158,
               (0x3B41F1, 0x3B41FE), 0x249440, (0x880B81, 0x880C1A, 0x880D5B)),
    27063612: ("20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d", 0x5AC, 0x3B3F70, 0x3B4158,
               (0x3B41F1, 0x3B41FE), 0x249440, (0x880B41, 0x880BDA, 0x880D1B)),
    27093864: ("12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33", 0x5AC, 0x3B40A0, 0x3B4288,
               (0x3B4321, 0x3B432E), 0x249570, (0x880C41, 0x880CDA, 0x880E1B)),
    27234833: ("598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6", 0x5AC, 0x3B4200, 0x3B43E8,
               (0x3B4481, 0x3B448E), 0x249570, (0x881031, 0x8810CA, 0x88120B)),
    # since 0.2.0-dev.33.18 (plays' SELECT writes the same field): the same writer, read, stores and fill as 27234833;
    # the client frame's three calls moved (static read, dev33/out/api-combat-input)
    27410447: ("189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478", 0x5AC, 0x3B4200, 0x3B43E8,
               (0x3B4481, 0x3B448E), 0x249570, (0x8810C1, 0x88115A, 0x88129B)),
}


def reflection(sha):
    doc = json.loads((ROOT / f"sigdb/types/client/{sha}.json").read_text())
    return {t["qualifiedName"]: t for t in doc["types"]}


def field(types, qualified, name):
    return next(f for f in types[qualified]["fields"] if f["name"] == name)


def rel32(img, at):
    return at + 5 + struct.unpack_from("<i", img, at + 1)[0]


class ActionbarDefinitions(unittest.TestCase):
    """What needs no exe: the fragment's shape, the reflection of the four builds, the core's checks."""

    @classmethod
    def setUpClass(cls):
        cls.doc = json.loads(FRAGMENT.read_text())

    def test_the_feature_names_what_it_reads_and_nothing_else(self):
        self.assertEqual("client", self.doc["side"])
        feature = self.doc["features"]["client.actionbar_input"]
        self.assertEqual(sorted([*self.doc["symbols"], "client/InputSample", "client/ActionbarFill"]), sorted(feature["symbols"]))
        self.assertEqual(sorted(self.doc["constants"]), sorted(feature["constants"]))
        # its own captures only: a lost probe here turns this feature off, never client.input_observation or game input
        patterns = " ".join(f["pattern"] for s in self.doc["symbols"].values() for f in s["find"])
        self.assertNotIn("{client/input.", patterns)
        self.assertNotIn("{client/cpi.digital", patterns)
        service = SERVICE.read_text()
        for name in [*self.doc["constants"], "client.actionbar_input"]:
            self.assertIn(f'"{name}"', service, name)

    def test_no_offset_is_fixed_and_the_selection_is_captured_twice(self):
        for name, c in self.doc["constants"].items():
            self.assertNotIn("value", c, name)
        holes = " ".join(f["pattern"] for s in self.doc["symbols"].values() for f in s["find"])
        self.assertEqual(2, holes.count("{client/cpi.actionbar_selection:d32}"))  # the fill's call and the writer's read
        self.assertEqual(1, holes.count("{client/cpi.actionbar_selection_value:d32}"))

    def test_the_four_builds_reflect_the_selection_where_the_game_reads_it(self):
        for build, (sha, offset, *_rest) in BUILDS.items():
            t = reflection(sha)
            base = field(t, "keen::ecs::ClientPlayerInput", "clientOnlyPlayerInput")["offset"]
            self.assertEqual(offset, base + field(t, "keen::ecs::ClientOnlyPlayerInput", "actionbarSelection")["offset"], build)
            sel = t["keen::ecs::SelectionInput"]
            self.assertEqual(2, sel["size"], build)
            self.assertEqual({"isAbsolute": 0, "selection": 1}, {f["name"]: f["offset"] for f in sel["fields"]}, build)
            # the writer's stores: data.actionbarSelectionAction's version (+0) and selectedIndex (+4)
            action = field(t, "keen::ecs::ClientPlayerInput", "data")["offset"] + \
                field(t, "keen::ecs::ClientPlayerInputData", "actionbarSelectionAction")["offset"]
            self.assertEqual(0x60, action, build)
            self.assertEqual({"versionData": 0, "selectedIndex": 4},
                             {f["name"]: f["offset"] for f in t["keen::ecs::ActionbarSelectionAction"]["fields"]}, build)

    def test_the_core_checks_the_capture_against_the_reflection(self):
        src = SERVICE.read_text()
        for name in ('"keen::ecs::ClientPlayerInput"', '"clientOnlyPlayerInput"', '"keen::ecs::ClientOnlyPlayerInput"',
                     '"actionbarSelection"'):
            self.assertIn(name, src)

    def test_the_server_composition_has_no_actionbar_input(self):
        doc = merged(ROOT / "sigdb/symbols/server.json")
        self.assertNotIn("client.actionbar_input", doc.get("features", {}))


class ActionbarSignatures(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        paths = [p for p in os.environ.get(ENV, "").split(":") if p]
        if not paths:
            raise unittest.SkipTest(f"set {ENV} to read-only copies of enshrouded.exe {' / '.join(map(str, BUILDS))}")
        cls.exes = {}
        for p in paths:
            sha = hashlib.sha256(Path(p).read_bytes()).hexdigest()
            build = next((b for b, v in BUILDS.items() if v[0] == sha), None)
            if build is None:
                raise AssertionError(f"{p}: sha256 {sha} is none of the client builds this test knows")
            cls.exes[build] = Path(p)

    def each(self):
        for build, exe in sorted(self.exes.items()):
            image = Image(exe)
            yield build, image, Resolver(image, merged(ROOT / "sigdb/symbols/client.json"))

    def test_every_pattern_matches_once_and_captures_the_offset(self):
        for build, image, resolver in self.each():
            sha, offset, writer, read, _stores, fill, _calls = BUILDS[build]
            syms, consts, features = resolver.run()
            self.assertTrue(features["client.actionbar_input"], build)
            self.assertEqual((True, offset), (consts["client/cpi.actionbar_selection"]["ok"],
                                              consts["client/cpi.actionbar_selection"]["value"]), build)
            self.assertEqual(offset + 1, consts["client/cpi.actionbar_selection_value"]["value"], build)
            self.assertEqual(read, syms["client/ActionbarSelectionRead"]["rva"], build)
            self.assertEqual(fill, syms["client/ActionbarFill"]["rva"], build)
            strategy = self.doc_find("client/ActionbarSelectionRead")
            self.assertEqual(1, len(resolver.scan(parse(strategy)[0], resolver.text_lo, resolver.text_hi, 3)), build)

    def doc_find(self, name):
        return json.loads(FRAGMENT.read_text())["symbols"][name]["find"][0]["pattern"]

    def test_the_read_is_the_input_action_writer_after_the_message(self):
        for build, image, resolver in self.each():
            sha, offset, writer, read, (store_index, store_version), fill, (call_writer, call_message, call_actions) = BUILDS[build]
            img = image.img
            syms, _, _ = resolver.run()
            # the client frame: the input writer, then the input message, then the input action writer
            self.assertEqual(syms["client/InputWriter"]["rva"], rel32(img, call_writer), build)
            self.assertEqual(syms["client/InputMessage"]["rva"], rel32(img, call_message), build)
            self.assertEqual(writer, rel32(img, call_actions), build)
            self.assertLess(call_writer, call_message)
            self.assertLess(call_message, call_actions)
            # the read lies in that writer, and its result goes to actionbarSelectionAction: index byte, then version
            self.assertLess(writer, read)
            self.assertLess(read, store_index)
            self.assertLess(store_index - read, 0x100)
            self.assertEqual(bytes.fromhex("45 88 4E 64"), bytes(img[store_index:store_index + 4]), build)  # mov [r14+64], r9b
            self.assertEqual(bytes.fromhex("41 89 46 60"), bytes(img[store_version:store_version + 4]), build)  # mov [r14+60], eax
            self.assertEqual(0xE8, img[store_version - 5], build)  # the version: the client world's step getter
            # the fill zeroes the selection first (xor eax, eax ... mov [rcx], eax): zero is the game's own "no input"
            self.assertEqual(bytes.fromhex("33 C0 4D 8B F9 89 01"), bytes(img[fill + 28:fill + 35]), build)

    def test_a_moved_read_turns_only_this_feature_off(self):
        for build, image, resolver in self.each():
            sha, offset, writer, read, *_rest = BUILDS[build]
            img = bytearray(image.img)
            img[read + 3:read + 7] = struct.pack("<I", offset + 0x10)  # the writer reads another field: the two captures disagree
            image.img = img
            syms, consts, features = Resolver(image, merged(ROOT / "sigdb/symbols/client.json")).run()
            self.assertFalse(features["client.actionbar_input"], build)
            if build != 26430625:  # 26430625: client.input_observation is off in this tree already
                self.assertTrue(features["client.input_observation"], build)
                self.assertTrue(features["client.game_input_sites"], build)


if __name__ == "__main__":
    unittest.main()
