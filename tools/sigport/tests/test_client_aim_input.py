# SPDX-License-Identifier: MIT
"""Read-only exact-build checks for kiln.client.game_input's aim (SECONDARY_ATTACK) and the ammunition's selection
(KILN_GAME_STEP_SELECT_AMMO, GameInputPlayer.SelectAmmo), both since 0.2.0-dev.33.22, kiln#359; docs/re/game-input.md "Aiming"
and "The ammunition's selection"; these tests never execute a game binary.

With keyboard and mouse the game aims the bow, staff or wand in hand by PlayerInputType Block, the right mouse button's
default, and only there (the weapon step tests the input's mode before it asks that candidate); RangedCombatArm is asked in
both modes. Kiln presses the one the game would take, and while it does takes the input out of the record's toggleConfig,
because the game's toggle rule ends a toggled input at its next press only. Kiln reads the fields by name from the build's
reflection; these tests check that the game reads them where the reflection says.

The ammunition's selection (a staff's spell): after the input message the client's input action writer reads
clientOnlyPlayerInput.inventoryStockSelection; an absolute place needs a known stock type and a place inside the list, a
relative step also that the program client_cycle_inventory_stock lets it cycle.

    KILN_AIM_INPUT_CLIENT_EXES=<27054636 copy>:...:<27410447 copy> \\
        python3 -I tools/sigport/tests/test_client_aim_input.py
(any subset, in any order; each is matched to its build by its sha256)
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

ROOT = Path(__file__).resolve().parents[3]
ENV = "KILN_AIM_INPUT_CLIENT_EXES"
CORE = ROOT / "native/core/src/services/client_game_input.cpp"
CORE_H = ROOT / "native/core/src/services/client_game_input.h"
# the client builds game input runs on -> sha256
BUILDS = {
    27054636: "9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c",
    27063612: "20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d",
    27093864: "12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33",
    27234833: "598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6",
    27410447: "189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478",
}
RECORD = "keen::ecs::ClientPlayerInput"
# the weapon step: cmp [input + mode], r13b (0); jne past it; mov r8b, <input>; lea rcx; mov rdx, r14; call <candidate>
BY_BLOCK = re.compile(rb"\x44\x38\xa8....\x75(.)\x41\xb0(.)\x48\x8d\x4c\x24.\x49\x8b\xd6\xe8(....)", re.S)
# ... and after it, in both modes: mov r9b, 0xc; lea rcx; mov r8b, <input>; mov rdx, r14
BY_ARM = re.compile(rb"\x41\xb1\x0c\x48\x8d\x4c\x24.\x41\xb0(.)\x49\x8b\xd6", re.S)
# the Block candidate: movzx eax, byte [item + equipment slot]; cmp al, 5; je; cmp al, 4; jne refused
SLOTS = re.compile(rb"\x0f\xb6\x80\x04\x01\x00\x00\x3c(.)\x74\x04\x3c(.)\x75", re.S)
# the input message: toggleConfig (8 bytes), doubleInputBindings, inputMode copied from the record (r13)
COPY = re.compile(rb"\x49\x8b\x85(....)\x48\x89\x85....\x41\x0f\xb6\x85(....)\x88\x85....\x41\x0f\xb6\x85(....)\x88\x85....", re.S)
# the toggle rule, whole: {down, down before, consumed, toggle, on before} -> on
TOGGLE = bytes.fromhex("80790300741e807902007525803900740e807901007508807904000f94c0c3"
                       "0fb64104c38039007408807902000f94c0c332c0c3")
# the aim camera's decision, whole: (keyboard and mouse in cl is 0, ranged in dl, RangedCombatArm in r8b, Block in r9b)
CAMERA = bytes.fromhex("84d274114584c0750984c975084584c97403b001c332c0c3")

# the input action writer: cmp byte [r14 + isAbsolute], 0; movzx r13d, <stock type>; je relative; cmp r13b, 7; jae out;
# mov rdi, [r12]; mov rbp, [rsp + x]; movzx ebx, byte [r14 + selection]; cmp rbx, [rdi + rbp + <list's count>]; jae out
SELECTION = re.compile(rb"\x41\x80\xbe(....)\x00\x44\x0f\xb6\xac\x24....\x74(.)\x41\x80\xfd(.)\x0f\x83(....)"
                       rb"\x49\x8b\x3c\x24\x48\x8b\x6c\x24.\x41\x0f\xb6\x9e(....)\x48\x3b\x9c\x2f....\x0f\x83(....)", re.S)
# its relative case: mov rax, [cycle state]; cmp byte [rax + 1], 0 (canCycle); je out; cmp byte [rax + 2], 0
# (isCyclingDisabled); jne out; cmp r13b, 7; jae out; ...; movzx r8d, byte [r14 + selection]
RELATIVE = re.compile(rb"\x48\x8b\x44\x24.\x80\x78(.)\x00\x74.\x80\x78(.)\x00\x75.\x41\x80\xfd(.)\x73."
                      rb"\x49\x8b\x14\x24\x48\x8b\x4c\x24.\x45\x0f\xb6\x86(....)", re.S)


def u32(b):
    return struct.unpack("<I", b)[0]


def reflection(sha):
    doc = json.loads((ROOT / f"sigdb/types/client/{sha}.json").read_text())
    return {t["qualifiedName"]: t for t in doc["types"]}


def field(types, qualified, name):
    return next(f for f in types[qualified]["fields"] if f["name"] == name)


def value(types, enum, name):
    return next(v["value"] for v in types[enum]["values"] if v["name"] == name)


def ammo_offset(t):
    return field(t, RECORD, "clientOnlyPlayerInput")["offset"] + \
        field(t, "keen::ecs::ClientOnlyPlayerInput", "inventoryStockSelection")["offset"]


class AimDefinitions(unittest.TestCase):
    """What needs no exe: the reflection of every build and the names the core asks it for."""

    def test_the_builds_reflect_the_fields_the_core_reads(self):
        for build, sha in BUILDS.items():
            t = reflection(sha)
            self.assertEqual(1544, t[RECORD]["size"], build)
            toggles, mode = field(t, RECORD, "toggleConfig"), field(t, RECORD, "inputMode")
            self.assertEqual((0x5A0, 0x5A9), (toggles["offset"], mode["offset"]), build)
            self.assertEqual((0, 1), (value(t, "keen::InputMode", "KeyboardMouse"), value(t, "keen::InputMode", "Gamepad")), build)
            pit = "keen::ecs::PlayerInputType"
            self.assertEqual((30, 51), (value(t, pit, "Block"), value(t, pit, "RangedCombatArm")), build)

    def test_the_builds_reflect_the_ammunitions_selection(self):
        for build, sha in BUILDS.items():
            t = reflection(sha)
            self.assertEqual(0x5AE, ammo_offset(t), build)
            self.assertEqual({"isAbsolute": 0, "selection": 1},
                             {f["name"]: f["offset"] for f in t["keen::ecs::SelectionInput"]["fields"]}, build)
            self.assertEqual({"canCycle": 1, "isCyclingDisabled": 2},
                             {f["name"]: f["offset"] for f in t["keen::ecs::ClientCycleInventoryStock"]["fields"]
                              if f["name"] in ("canCycle", "isCyclingDisabled")}, build)
        src = CORE.read_text()
        for name in ('"clientOnlyPlayerInput"', '"keen::ecs::ClientOnlyPlayerInput"', '"inventoryStockSelection"'):
            self.assertIn(name, src)

    def test_the_core_reads_them_by_name(self):
        src = CORE.read_text()
        for name in ('"inputMode"', '"toggleConfig"', '"keen::InputMode"', '"KeyboardMouse"'):
            self.assertIn(name, src)
        header = CORE_H.read_text()
        self.assertRegex(header, r"kSlotMidRange = 4\b")
        self.assertRegex(header, r"kSlotRanged = 5\b")


class AimCode(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        paths = [p for p in os.environ.get(ENV, "").split(":") if p]
        if not paths:
            raise unittest.SkipTest(f"set {ENV} to read-only copies of enshrouded.exe {' / '.join(map(str, BUILDS))}")
        cls.images = {}
        for p in paths:
            sha = hashlib.sha256(Path(p).read_bytes()).hexdigest()
            build = next((b for b, v in BUILDS.items() if v == sha), None)
            if build is None:
                raise AssertionError(f"{p}: sha256 {sha} is none of the client builds this test knows")
            cls.images[build] = (bytes(Image(Path(p)).img), reflection(sha))

    def once(self, pattern, img, build):
        found = list(pattern.finditer(img))
        self.assertEqual(1, len(found), build)
        return found[0]

    def test_block_aims_with_keyboard_and_mouse_only_and_arm_in_both_modes(self):
        for build, (img, t) in sorted(self.images.items()):
            pit = "keen::ecs::PlayerInputType"
            m = self.once(BY_BLOCK, img, build)
            self.assertEqual(value(t, pit, "Block"), m.group(2)[0], build)
            after = m.start() + 9 + m.group(1)[0]  # jne's target: past the Block candidate
            self.assertGreater(after, m.end(), build)
            arm = BY_ARM.search(img, after)
            self.assertIsNotNone(arm, build)
            self.assertLess(arm.start() - after, 0x40, build)
            self.assertEqual(value(t, pit, "RangedCombatArm"), arm.group(1)[0], build)
            # the Block candidate takes an item of the slots RangeWeapon or MidRangeWeapon, as the core does
            candidate = m.end() + struct.unpack("<i", m.group(3))[0]
            slots = SLOTS.search(img, candidate, candidate + 0x280)
            self.assertIsNotNone(slots, build)
            self.assertEqual({4, 5}, {slots.group(1)[0], slots.group(2)[0]}, build)

    def test_the_message_copies_the_fields_the_core_changes_and_reads(self):
        for build, (img, t) in sorted(self.images.items()):
            m = self.once(COPY, img, build)
            self.assertEqual([field(t, RECORD, n)["offset"] for n in ("toggleConfig", "doubleInputBindings", "inputMode")],
                             [u32(g) for g in m.groups()], build)

    def test_the_toggle_rule_and_the_cameras_decision_are_the_ones_read(self):
        for build, (img, _t) in sorted(self.images.items()):
            self.assertEqual(1, img.count(TOGGLE), build)
            self.assertEqual(1, img.count(CAMERA), build)

    def test_the_ammunitions_selection_is_read_where_it_is_reflected(self):
        for build, (img, t) in sorted(self.images.items()):
            at = ammo_offset(t)
            m = self.once(SELECTION, img, build)
            self.assertEqual((at, at + 1), (u32(m.group(1)), u32(m.group(5))), build)
            self.assertEqual(7, m.group(3)[0], build)  # keen::ecs's stock types
            # both refusals of an absolute place leave by the same way, and no test of canCycle is between them
            self.assertEqual(m.start(4) + 4 + u32(m.group(4)), m.start(6) + 4 + u32(m.group(6)), build)
            relative = RELATIVE.match(img, m.start(2) + 1 + m.group(2)[0])  # je's target
            self.assertIsNotNone(relative, build)
            self.assertEqual((1, 2, 7, at + 1), (relative.group(1)[0], relative.group(2)[0], relative.group(3)[0],
                                                 u32(relative.group(4))), build)


if __name__ == "__main__":
    unittest.main()
