# SPDX-License-Identifier: MIT
"""Read-only exact-build checks for every named call of gameFunctions ("calls") on client 27410447 and server
27410843. These tests never execute a game binary.

For each name and side: its sigdb row resolves once, inside the function the registry lists it under; the exe holds a
call there; and the call goes to the start of the function the name says it calls, or to a jump the linker left that
goes there. Without an exe only Names and Patterns run.

    KILN_LISTED_CLIENT_EXE=<read-only enshrouded.exe 27410447> KILN_LISTED_SERVER_EXE=<enshrouded_server.exe 27410843> \\
        python3 -I tools/sigport/tests/test_named_calls.py
"""
import hashlib
import json
import os
from pathlib import Path
import re
import struct
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from peimg import Image
from sides import merged
from sigdb_check import Resolver

ROOT = Path(__file__).resolve().parents[3]
SHA = {"client": "189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478",  # client 27410447
       "server": "8fbc801bcbe6645cf0a37f8f98a7d9352e475506bb7118640f55e9037814a427"}  # server 27410843
ENTRIES = json.loads((ROOT / "schema/registry/gameFunctions.json").read_text())["entries"]


def calls(side):
    """(name, the function it is in, the call, the function it goes to) for one side."""
    by_id = {entry["id"]: entry for entry in ENTRIES}
    for entry in ENTRIES:
        for call in entry.get("calls", []):
            if call.get("side", entry["side"]) in (side, "both"):
                yield f"{entry['id']}#{call['name']}", entry, call, by_id[call["callee"]]


# since 1.0: the row walk at the start of seven of the game's programs, by the name its program table gives each body
ROW_WALKS = {"client.cursor": "client_cursor", "items.actionbarSetup": "setup_actionbar",
             "preview.localProducer": "local_player_ui_render_setup", "visuals.collectionModels": "render_collection_models",
             "items.inventorySetup": "inventory_setup", "items.inventorySetupInit": "inventory_setup_init",
             "ui.unlockedRecipes": "unlocked_recipes_ui"}
ON_SERVER = {"items.actionbarSetup", "items.inventorySetup", "items.inventorySetupInit"}


def program_body(image, name):
    """The function the game's program table runs for the program `name`, None where it holds none."""
    lo, size = image.sections[".text"]
    for m in re.finditer(re.escape(name.encode()) + rb"\0", image.img):
        pointer = struct.pack("<Q", image.base + m.start())
        at = image.img.find(pointer)
        while at >= 0:
            body = struct.unpack_from("<Q", image.img, at + 16)[0] - image.base  # name, then flags, then the body
            if lo <= body < lo + size:
                return body
            at = image.img.find(pointer, at + 8)
    return None


def pieces(image):
    """.pdata rows by start, and the first piece of the function each belongs to (chained unwind info)."""
    va, size = image.sections[".pdata"]
    rows = sorted(r for r in (struct.unpack_from("<III", image.img, at) for at in range(va, va + size - 11, 12)) if r[0])

    def first(row):
        for _ in range(16):
            if not (image.img[row[2]] >> 3) & 4:
                return row[0]
            row = struct.unpack_from("<III", image.img, row[2] + 4 + ((image.img[row[2] + 2] + 1) & ~1) * 2)
        raise ValueError("unwind chain too long")

    return rows, first


def rel_target(image, at):
    return at + 5 + struct.unpack_from("<i", image.img, at + 1)[0]


class Names(unittest.TestCase):
    def test_primary_view_is_one_client_call(self):
        rows = [(side, name, target["id"]) for side in ("client", "server")
                for name, entry, _, target in calls(side) if entry["id"] == "render.primaryFrame"]
        self.assertEqual([("client", "render.primaryFrame#primaryView", "render.view")], rows)

    def test_dialog_and_scene_calls_are_client_only(self):
        expected = {
            "ui.textInputDialog#titleText": "ui.nativeTextLine",
            "ui.textInputDialog#emptyHint": "ui.nativeTextLine",
            "ui.textInputDialog#messageLine": "ui.nativeTextLine",
            "render.sceneDraw#instanceStage": "render.instanceStage",
            "render.fogUpdate#fogModelLoad": "render.fogModelLoad",
            "render.sceneLevelUpdate#fogModelUpdate": "render.fogModelUpdate",
        }
        for side in ("client", "server"):
            found = {name: target["id"] for name, _, _, target in calls(side) if name in expected}
            self.assertEqual(expected if side == "client" else {}, found)

    def test_shroud_map_and_loot_calls(self):
        shared = {"world.shroudStep#update": "world.shroudUpdate", "world.shroudCreate#update": "world.shroudUpdate",
                  "world.shroudRootGone#clear": "world.shroudSet",
                  "build.tileReads#firstPoll": "build.tilePoll", "build.tileReads#nextPoll": "build.tilePoll"}
        client = {"world.shroudClientStep#update": "world.shroudUpdate", "ui.mapPictureJob#copy": "ui.mapPictureCopy",
                  "world.shroudClientRootGone#clear": "world.shroudSet",
                  "ui.mapCanvasDraw#picture": "ui.mapPicture", "ui.survivalMeters#shroudMessage": "ui.hudShroudMessage",
                  "ui.shroudSounds#deadly": "ui.playSound", "ui.shroudSounds#enter": "ui.playSoundPaused",
                  "ui.mapInput#pinEditor": "ui.pinEditor", "ui.lootHud#itemView": "ui.itemView",
                  "ui.itemDetail#textColumnEnd": "ui.frameEnd"}
        for side in ("client", "server"):
            found = {name: target["id"] for name, _, _, target in calls(side)}
            for name, expected in (shared | client).items():
                with self.subTest(side=side, name=name):
                    self.assertEqual(expected if side == "client" or name in shared else None, found.get(name))

    def test_every_name_is_unique_and_goes_to_a_listed_function_of_its_side(self):
        for side in ("client", "server"):
            seen = set()
            for name, _entry, call, callee in calls(side):
                with self.subTest(side=side, name=name):
                    self.assertNotIn(name, seen)
                    seen.add(name)
                    self.assertTrue(call["displayName"].strip())
                    self.assertIn(callee["side"], (side, "both"))

    def test_the_seven_row_walks_have_names(self):
        for side, functions in (("client", ROW_WALKS), ("server", ON_SERVER)):
            to = {name: callee["id"] for name, _entry, _call, callee in calls(side)}
            for function in functions:
                with self.subTest(side=side, function=function):
                    self.assertEqual("world.iterBegin", to.get(f"{function}#rowsBegin"))


class Patterns(unittest.TestCase):
    # Calls with neighbours that go to the same function: what sets each apart (the colour slot, the button, the state,
    # the tile's name) belongs to its pattern, or a changed build could hand the name to a neighbour.
    TELLS = {
        "ui/TextInputDialog.TitleTextCall": "66 C7 85 ?? ?? ?? ?? 02 02",
        "ui/TextInputDialog.EmptyHintCall": "0F 29 45 80 F2 0F 11 4D 90 E8",
        "ui/TextInputDialog.MessageLineCall": "66 48 0F 7E F2",
        "outline/Palette0.Group1.Group3ColourCall": "8B 53 60 E8",
        "outline/Palette0.Group1.Group4ColourCall": "8B 53 64 E8",
        "outline/Palette1.Group1.Group1ColourCall": "8B 53 58 E8",
        "outline/Palette1.Group1.Group4ColourCall": "8B 53 64 E8",
        "world/PlayerSystem.UpdraftCheckCall": "B2 09 E8",
        "world/PlayerSystem.NextRowCall": "84 C0 0F 85",
        "world/ShroudRootGone.ClearCall": "45 33 C0 48 8B 4C 24 30 8B 12 E8",
        "world/ShroudClientRootGone.ClearCall": "45 33 C0 48 8B 4C 24 30 8B 12 E8",
        "players/ControlLocomotionSystem.GlidingCheckCall": "B2 25 E8",
        "ui/AirborneHints.CancelHintCall": "B1 17",
        "ui/PlaySelectMenu.SessionStarterTileCall": "48 B8 8A 7D 5C 07 CA D9 BD 37",
        "ui/PlaySelectMenu.TileSizeCall": "48 B8 8A 7D 5C 07 CA D9 BD 37",
        "ui/PlaySelectMenu.JoinTileSizeCall": "48 B8 25 CE 44 A4 6B 0D 0A 30",
    }

    def test_a_call_among_equals_is_found_by_what_sets_it_apart(self):
        for side in ("client", "server"):
            rows = json.loads((ROOT / f"sigdb/symbols/{side}.d/calls.json").read_text())["symbols"]
            for symbol, tell in self.TELLS.items():
                if side == "server" and symbol not in rows:
                    continue  # a client call
                with self.subTest(side=side, symbol=symbol):
                    for find in rows[symbol]["find"]:
                        self.assertIn(tell, find["pattern"])


class Exe:
    side = ""

    @classmethod
    def setUpClass(cls):
        exe = os.environ.get(f"KILN_LISTED_{cls.side.upper()}_EXE")
        if not exe:
            raise unittest.SkipTest(f"set KILN_LISTED_{cls.side.upper()}_EXE to a read-only copy of the exe")
        if hashlib.sha256(Path(exe).read_bytes()).hexdigest() != SHA[cls.side]:
            raise unittest.SkipTest(f"{exe} is not the build these names were reviewed on")
        cls.image = Image(exe)
        cls.symbols = Resolver(cls.image, merged(ROOT / f"sigdb/symbols/{cls.side}.json")).run()[0]
        cls.rows, cls.first = pieces(cls.image)

    def function_of(self, rva):
        lo, hi = 0, len(self.rows)
        while lo < hi:
            mid = (lo + hi) // 2
            lo, hi = (mid + 1, hi) if self.rows[mid][0] <= rva else (lo, mid)
        row = self.rows[lo - 1] if lo else None
        return type(self).first(row) if row and row[0] <= rva < row[1] else None

    def rva(self, symbol):
        found = self.symbols.get(symbol, {})
        self.assertTrue(found.get("ok"), f"{symbol}: {found}")
        return found["rva"]

    def test_every_name_is_a_call_to_its_function(self):
        for name, entry, call, callee in calls(self.side):
            with self.subTest(name):
                site = self.rva(call["symbol"])
                self.assertEqual(0xE8, self.image.img[site], "a call instruction")
                # A few entries are anchored inside their function, so compare the functions both places are in.
                self.assertEqual(self.function_of(self.rva(entry["symbol"])), self.function_of(site),
                                 "inside the function it is listed under")
                target, start = rel_target(self.image, site), self.rva(callee["symbol"])
                if target != start:
                    self.assertEqual(0xE9, self.image.img[target], "not its callee, so a jump to it")
                    self.assertEqual(start, rel_target(self.image, target))

    def test_the_row_walks_are_in_the_programs_they_say(self):
        symbols = {entry["id"]: entry["symbol"] for entry in ENTRIES}
        for function, program in ROW_WALKS.items():
            with self.subTest(function):
                body = program_body(self.image, program)
                if self.side == "server" and function not in ON_SERVER:
                    self.assertIsNone(body)  # the server's table names it and runs nothing: no name there
                else:
                    self.assertEqual(self.rva(symbols[function]), body)

    def test_only_the_remove_fog_programs_clear_the_patch_on_initialization(self):
        # Deshrouded 1.1.0 (MIT, Copyright (c) 2026 Greeneye0). Only these callers
        # read the id from the entity and clear r8d before calling the setter.
        expected = {"world/ShroudRootGone": ("server_remove_fog_init", 0x34D9DF if self.side == "client" else 0x10AFCF)}
        if self.side == "client":
            expected["world/ShroudClientRootGone"] = ("client_remove_fog_init", 0x30976F)
        setter = self.rva("world/ShroudSet")
        prefix = bytes.fromhex("48 8B 54 24 28 45 33 C0 48 8B 4C 24 30 8B 12 E8")
        lo, size = self.image.sections[".text"]
        sites = {m.end() - 1 for m in re.compile(re.escape(prefix)).finditer(self.image.img, lo, lo + size)
                 if rel_target(self.image, m.end() - 1) == setter}
        self.assertEqual({at for _, at in expected.values()}, sites)
        for symbol, (program, at) in expected.items():
            with self.subTest(program):
                self.assertEqual(program_body(self.image, program), self.rva(symbol))
                self.assertEqual(at, self.rva(symbol + ".ClearCall"))

    def test_no_two_names_share_a_call(self):
        at = {}
        for name, _entry, call, _callee in calls(self.side):
            at.setdefault(self.rva(call["symbol"]), []).append(name)
        self.assertEqual({}, {f"{rva:#x}": names for rva, names in at.items() if len(names) > 1})


class ClientCalls(Exe, unittest.TestCase):
    side = "client"

    def test_primary_view_is_between_frame_setup_and_camera_capture(self):
        frame = self.rva("render/PrimaryFrame")
        view = self.rva("render/PrimaryFrame.PrimaryViewCall")
        ready = self.rva("camera/VisualFrameReady")
        # The frame that publishes the camera calls this parent before FrameReady.
        start = self.function_of(ready)
        self.assertEqual([0x86736b], [at for at in range(start, ready)
                                     if self.image.img[at] == 0xe8 and rel_target(self.image, at) == frame])
        self.assertEqual(0x868267, view)
        self.assertEqual(frame, self.function_of(view))
        self.assertEqual(self.rva("preview/InnerRender"), rel_target(self.image, view))
        self.assertEqual(bytes.fromhex("4C 8D 4D F0"), self.image.img[view - 60:view - 56])  # input in R9
        self.assertEqual(bytes.fromhex("48 89 44 24 20"), self.image.img[view - 19:view - 14])  # stack0
        self.assertEqual(bytes.fromhex("0F 10 30"), self.image.img[view + 5:view + 8])  # result in RAX
        # The camera in that input starts at rbp+40 (R9+56). The scene
        # consumes the same offset, initializes the perspective descriptor
        # with reversed depth and passes it to the named matrix call.
        code = self.image.img
        self.assertIn(bytes.fromhex("0F 11 4D 28"), code[frame:view])
        self.assertIn(bytes.fromhex("F2 0F 11 4D 68"), code[frame:view])
        projection = self.rva("preview/SceneRender.SceneProjectionCall")
        self.assertEqual(bytes.fromhex("49 8D 50 38"), code[projection - 59:projection - 55])
        desc = rel_target(self.image, projection - 31)
        self.assertEqual(bytes.fromhex("C6 43 48 01 0F B6 57 44"), code[desc + 29:desc + 37])
        self.assertEqual(self.rva("render/ProjectionMatrix"), rel_target(self.image, projection))

    def test_map_picture_copy_has_the_three_copy_markers(self):
        # Deshrouded 1.1.0 (MIT, Copyright (c) 2026 Greeneye0). The adjacent poll
        # has none of these accesses. Both instructions are calls inside this job.
        at = self.rva("ui/MapPictureJob.CopyCall")
        target = rel_target(self.image, at)
        self.assertEqual(self.rva("ui/MapPictureCopy"), target)
        markers = ("80 BB 84 00 00 00 03", "49 8B 86 90 00 00 00", "8B 7B 68")
        code = self.image.img[target:target + 0x700]
        self.assertEqual([3, 3, 1], [code.count(bytes.fromhex(marker)) for marker in markers])


class ServerCalls(Exe, unittest.TestCase):
    side = "server"


if __name__ == "__main__":
    unittest.main()
