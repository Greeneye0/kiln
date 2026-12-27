# SPDX-License-Identifier: MIT
"""Read-only exact-build checks for the game functions listed for hosted mods (listed-functions.json beside this file:
symbol -> address on client 27410447 and server 27410843). These tests never execute a game binary.

Every one resolves to its reviewed address, matches once, starts a function, and is what a gameFunctions entry names; a
function on both sides has an entry for both. No function has two entries. Without an exe only the catalog's checks run.

    KILN_LISTED_CLIENT_EXE=<read-only enshrouded.exe 27410447> KILN_LISTED_SERVER_EXE=<enshrouded_server.exe 27410843> \\
        python3 -I tools/sigport/tests/test_listed_functions.py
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
LISTED = json.loads((Path(__file__).parent / "listed-functions.json").read_text())
SHA = {"client": "189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478",  # client 27410447
       "server": "8fbc801bcbe6645cf0a37f8f98a7d9352e475506bb7118640f55e9037814a427"}  # server 27410843


# Leaf functions without a stack frame have no row in the exe's function table; the byte before them is padding or a return.
LEAVES = {
    "world/RecordPart",
    "world/RecordTemplatePart",
    "assets/ResourceRelease",
    "build/TilePoll",
    "IsLocalPlayer",
    "abilities/AbilityTest",
    "body/InstanceSetTransformsThunk",
    "markers/TypeRecord",
    "ownpose/Submit",
    "players/ButtonHeld",
    "players/EquipmentVisibility",
    "players/TravelRefusal",
    "render/CullPixelScale",
    "render/CullViewCopy",
    "render/HideThreshold",
    "render/MatrixClear",
    "ui/ClipPop",
    "ui/DrawImageColour",
    "ui/DrawImageRef",
    "ui/ErrorRespond",
    "ui/FrameSetSize",
    "ui/OpacityPop",
    "world/ShroudClear",
}


# Functions that two released entries name. A released name stays, so these stay; no other function may be listed twice.
TWICE = {
    ("combat.isEnemyFaction", "npcai.factionHostileValue"),
    ("combat.isFriendFaction", "npcai.factionFriendValue"),
    ("content.itemShown", "tools.rootIdentity"),
    ("items.attrChangedU32", "players.attrRecompute"),
    ("items.guidToItemId", "ui.entityCheckGuidToSeq"),
    ("players.skillTreeConnected", "skills.treeConnected"),
    ("players.skillUiRebuild", "skills.uiRebuild"),
    ("rules.playerNameplates", "ui.doCachedHealthWidgets"),
    ("ui.frameEnd", "ui.uiScopeClose"),
}


# The client captures these call targets from terrain, station and input hint code. Each is an independent
# check of the address of a listed function. Only that function has a registry entry.
WITNESSES = {
    "region/AllMark": "render/TerrainMarkDirty",
    "region/BoxMark": "render/TerrainMarkDirty",
    "region/ChildMark": "render/TerrainMarkDirty",
    "region/Process": "render/VeinProcess",
    "ui/ActionHintBindingDraw": "ui/BindingRow",  # E8 target at ui/ActionHintDrawCall
    "ui/EntityScreenComponent": "world/RecordPart",  # read out of the station screens' bytes
}


# Getters that take nothing: their return type is the whole signature.
NO_PARAMS = {"render/HideThreshold"}


def function_starts(image):
    va, size = image.sections[".pdata"]
    return {struct.unpack_from("<I", image.img, at)[0] for at in range(va, va + size - 11, 12)}


class Catalog(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        doc = json.loads((ROOT / "schema/registry/gameFunctions.json").read_text())
        cls.entries = doc["entries"]
        cls.by_symbol = {entry["symbol"]: entry for entry in cls.entries}

    def test_every_symbol_has_an_entry_for_its_sides(self):
        for symbol in sorted(set(LISTED["client"]) | set(LISTED["server"])):
            with self.subTest(symbol):
                sides = [side for side in ("client", "server") if symbol in LISTED[side]]
                self.assertEqual("both" if len(sides) == 2 else sides[0], self.by_symbol[symbol]["side"])

    def test_every_mode_but_observe_has_typed_parameters(self):
        for symbol in sorted(set(LISTED["client"]) | set(LISTED["server"])):
            with self.subTest(symbol):
                entry = self.by_symbol[symbol]
                if set(entry["modes"]) - {"observe"} and symbol not in NO_PARAMS:
                    self.assertTrue(entry["params"])

    def test_no_function_has_two_entries(self):
        for side in ("client", "server"):
            symbols = json.loads((ROOT / f"sigdb/builds/{side}/{SHA[side]}.json").read_text())["symbols"]
            at = {}
            for entry in self.entries:
                if entry["side"] in (side, "both"):
                    at.setdefault(symbols[entry["symbol"]], []).append(entry["id"])
            twice = {tuple(sorted(ids)) for ids in at.values() if len(ids) > 1}
            with self.subTest(side):
                self.assertEqual(set(), twice - TWICE, "list a function once: the released entry is the one to use")


class Signatures:
    side = ""

    @classmethod
    def setUpClass(cls):
        exe = os.environ.get(f"KILN_LISTED_{cls.side.upper()}_EXE")
        if not exe:
            raise unittest.SkipTest(f"set KILN_LISTED_{cls.side.upper()}_EXE to a read-only copy of the exe")
        if hashlib.sha256(Path(exe).read_bytes()).hexdigest() != SHA[cls.side]:
            raise unittest.SkipTest(f"{exe} is not the build these addresses were reviewed on")
        cls.image = Image(exe)
        cls.symbols = Resolver(cls.image, merged(ROOT / f"sigdb/symbols/{cls.side}.json")).run()[0]
        cls.starts = function_starts(cls.image)

    def test_each_resolves_once_at_a_function_start(self):
        for symbol, address in LISTED[self.side].items():
            with self.subTest(symbol):
                found = self.symbols[symbol]
                self.assertTrue(found.get("ok"), found)
                self.assertEqual(int(address, 16), found["rva"])
                if symbol in LEAVES:
                    self.assertIn(self.image.img[found["rva"] - 1], (0x90, 0xC3, 0xCC))
                else:
                    self.assertIn(found["rva"], self.starts)

    def test_no_other_symbol_names_the_same_function(self):
        at = {int(address, 16): symbol for symbol, address in LISTED[self.side].items()}
        other = {name: at[r["rva"]] for name, r in self.symbols.items()
                 if r.get("ok") and r.get("rva") in at and at[r["rva"]] not in (name, WITNESSES.get(name))}
        self.assertEqual({}, other)


class ClientSignatures(Signatures, unittest.TestCase):
    side = "client"

    def test_captured_targets_match_listed_functions(self):
        for witness, symbol in WITNESSES.items():
            with self.subTest(witness=witness, symbol=symbol):
                found = self.symbols[witness]
                self.assertTrue(found.get("ok"), found)
                self.assertEqual(int(LISTED[self.side][symbol], 16), found["rva"])


class ServerSignatures(Signatures, unittest.TestCase):
    side = "server"


if __name__ == "__main__":
    unittest.main()
