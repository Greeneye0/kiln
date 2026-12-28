#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The figure's swinging lines: the eight bytes kiln.visuals changes for them, on the measured client binaries.

python3 -I native/services/visuals/tests/figure_lines_sigdb_test.py

Verifies visuals.figure_lines (client.d/figure-lines.json) on all six clients:
  - every name resolves once, with the game's bytes and with Kiln's in place, to the same address; the layout numbers
  - each guard is the jump right after a compare of the place with 0xffff; Kiln's byte makes it "0xffff or above" with the same length and
    target; the way for such a place writes nothing (or, for the read, only the joints' rest pose)
  - no function was missed: whatever multiplies by a block's size is one of the seven, the add, the solver, the constructor or a queue
    function that tests its own table for 0xffff first
  - the figure's scene and the world's are the only ones that set up a pool, with 1 and 16 blocks in the same field, and the constructor
    takes any number of blocks
  - a changed byte in any pattern turns the feature off
Requires Capstone; static in-memory PE inspection only (nothing launched or written).
"""
import copy
import hashlib
import re
import sys
import unittest
from pathlib import Path

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path[:0] = [str(ROOT / "tools" / "sigport"), str(Path(__file__).resolve().parent)]
from body_physics_sigdb_test import CLIENTS  # noqa: E402  # the measured programs
from capstone import CS_ARCH_X86, CS_MODE_64, Cs  # noqa: E402
from capstone.x86_const import X86_OP_MEM  # noqa: E402
from peimg import Image  # noqa: E402
from sides import merged  # noqa: E402
from sigdb_check import Resolver  # noqa: E402

FEATURE = "visuals.figure_lines"
GUARDS = {  # the game's byte, Kiln's, and 27410447's address
    "models/ChainRemoveGuard": (0x84, 0x83, 0x1212C77),
    "models/ChainCollidersGuard": (0x84, 0x83, 0x1215DBE),
    "models/ChainGravityGuard": (0x74, 0x73, 0x1215EA6),
    "models/ChainAirGuard": (0x74, 0x73, 0x1215EF6),
    "models/ChainMoveGuard": (0x84, 0x83, 0x1216477),
    "models/ChainPlaceGuard": (0x84, 0x83, 0x12163D7),
    "models/ChainReadGuard": (0x75, 0x72, 0x1214F6C),
}
ROOM = ("models/FigureLineBlocks", 1, 8, 0x244453)
CONSTANTS = {"models/inst.lines": 0xD0, "models/inst.line_count": 0xD8, "models/inst.line_record_bytes": 0x90, "models/render.line_queue": 0x9E8,
             "models/render.line_pool": 0x9E0, "models/pool.free": 0x28, "models/pool.room": 0x30}
HOLE = re.compile(r"\{[^:{}]+:(\w+)\}")
NEW_NAME = {"je": "jae", "jne": "jb"}
LATEST = 27410447


def subdoc(doc):
    names, symbols = list(doc["features"][FEATURE]["symbols"]), {}
    while names:
        name = names.pop()
        if name not in symbols:
            symbols[name] = doc["symbols"][name]
            names += [f["scope"]["symbol"] for f in doc["symbols"][name]["find"] if "scope" in f]
    constants = {n: doc["constants"].get(n, {}) for n in doc["features"][FEATURE]["constants"]}
    return {"symbols": symbols, "constants": constants, "features": {FEATURE: doc["features"][FEATURE]}}


def with_bytes(image, changes):
    raw = bytearray(image.img)
    for rva, value in changes.items():
        raw[rva] = value
    out = copy.copy(image)
    out.img = bytes(raw)
    tva, vsz = out.sections[".text"]
    out.text = out.img[tva:tva + vsz]
    return out


def make_case(steam, path):
    class FigureLines(unittest.TestCase):
        @classmethod
        def setUpClass(cls):
            cls.image = Image(path)
            cls.doc = subdoc(merged(ROOT / "sigdb/symbols/client.json"))
            cls.symbols, cls.constants, cls.features = Resolver(cls.image, cls.doc).run()
            cls.cs = Cs(CS_ARCH_X86, CS_MODE_64)
            cls.cs.detail = True

        def code(self, at, size):
            return list(self.cs.disasm(self.image.img[at:at + size], at))

        def at(self, name):
            return self.symbols[name]["rva"]

        def test_names_and_numbers(self):
            bad = {n: r.get("error") for n, r in self.symbols.items() if not r.get("ok")}
            self.assertTrue(self.features.get(FEATURE), bad)
            self.assertEqual({n: self.constants[n]["value"] for n in CONSTANTS}, CONSTANTS)
            for name, (game, _, latest) in GUARDS.items():
                self.assertEqual(self.image.img[self.at(name)], game, name)
                if steam == LATEST:
                    self.assertEqual(self.at(name), latest, name)
            self.assertEqual(int.from_bytes(self.image.img[self.at(ROOM[0]):][:4], "little"), ROOM[1])
            if steam == LATEST:
                self.assertEqual(self.at(ROOM[0]), ROOM[3])
            rows = {b["steam_build"]: b for b in self.doc["features"][FEATURE]["qualification"]["builds"]}
            self.assertEqual(rows[steam]["exe_sha256"], hashlib.sha256(path.read_bytes()).hexdigest())
            self.assertEqual(rows[steam]["constants"], CONSTANTS)

        def test_the_same_places_with_the_change_in(self):
            changes = {self.at(n): v[1] for n, v in GUARDS.items()} | {self.at(ROOM[0]): ROOM[2]}
            self.assertEqual(len(changes), 8)
            symbols, _, features = Resolver(with_bytes(self.image, changes), self.doc).run()
            self.assertTrue(features.get(FEATURE))
            self.assertEqual({n: s.get("rva") for n, s in symbols.items()}, {n: s.get("rva") for n, s in self.symbols.items()})

        def test_each_guard_is_the_jump_after_the_compare(self):
            for name, (game, kiln, _) in GUARDS.items():
                byte = self.at(name)
                near = game == 0x84
                jump, size = byte - near, 6 if near else 2
                before = 7 if name == "models/ChainReadGuard" else 6
                compare, old = self.code(jump - before, before + size)
                self.assertEqual((compare.mnemonic, compare.op_str), ("cmp", "r8d, 0xffff" if before == 7 else "edx, 0xffff"), name)
                changed = with_bytes(self.image, {byte: kiln})
                new, = self.cs.disasm(changed.img[jump:jump + size], jump)
                self.assertEqual((new.mnemonic, new.size, new.op_str), (NEW_NAME[old.mnemonic], old.size, old.op_str), name)
                target = old.operands[0].imm
                if old.mnemonic == "je":  # to the function's end: nothing but its way out
                    way = self.code(target, 16)
                    way = way[:[i.mnemonic for i in way].index("ret")]
                    self.assertTrue(all(i.mnemonic in ("add", "pop") for i in way), f"{name}: {way}")
                else:  # on to the rest pose: the joints handed in, never the pool
                    way = self.code(jump + size, target - jump - size)
                    self.assertTrue(way and not any(o.type == X86_OP_MEM and "+ 0x48]" in i.op_str for i in way for o in i.operands), name)

        @classmethod
        def named_from(cls):  # what the code calls, jumps to or takes the address of -> from where; one pass over the program
            if not hasattr(cls, "names"):
                text, (tva, _) = cls.image.text, cls.image.sections[".text"]
                cls.names = {}
                for m in re.finditer(rb"[\xe8\xe9]|\x0f[\x80-\x8f]|[\x48\x4c]\x8d[\x05\x0d\x15\x1d\x25\x2d\x35\x3d]", text):
                    target = tva + m.end() + 4 + int.from_bytes(text[m.end():m.end() + 4], "little", signed=True)
                    if tva <= target < tva + len(text):
                        cls.names.setdefault(target, []).append((tva + m.start(), m[0]))
            return cls.names

        def calls_to(self, target):
            return [at for at, how in self.named_from().get(target, []) if how == b"\xe8"]

        def hits(self, regex):
            text, (tva, _) = self.image.text, self.image.sections[".text"]
            return [tva + m.start() for m in re.finditer(regex, text, re.S)]

        def named_nowhere(self, function):  # not in the code, and not in the data
            return function not in self.named_from() and self.image.img.count((self.image.base + function).to_bytes(8, "little")) == 0

        def test_no_function_was_missed(self):
            uses = self.hits(rb"[\x48-\x4f]\x69[\xc0-\xff]\x00\x51\x00\x00")  # a place, or a number of blocks, times a block's size
            self.assertEqual(len(uses), 32)
            left = {u for u in uses if u >= 0x20000}  # below: the solver's versions, from a first block to a last one
            self.assertEqual(len(uses) - len(left), 12)

            def take(begin, size, what, want=1):
                found = {u for u in left if begin <= u < begin + size}
                self.assertEqual(len(found), want, what)
                left.difference_update(found)

            for name in GUARDS:
                use = min(u for u in left if u > self.at(name))
                self.assertLess(use - self.at(name), 0xB0, name)
                left.remove(use)
            take(self.at("models/Chain2CpuAdd"), 0x100, "add")
            # the reads of a line's joints: they write to nothing of the pool. One is called by the guarded read, after its jump, and by the
            # queue's own functions with 16-bit places
            readers = self.hits(rb"\x41\x81\xf8\xff\xff\x00\x00\x0f\x84.{4}\x48\x8b\x52\x48")
            self.assertEqual([len(self.calls_to(r)) for r in readers], [6, 0, 0])
            for reader in readers:
                take(reader, 0x30, "joints for the queue")
            self.assertTrue(all(self.named_nowhere(r) for r in readers[1:]))
            # five more take a place and leave only 0xffff alone: one adds to a line's weight, one draws its joints, three read one number.
            # Nothing calls them, so they have no guard; a build in which something does fails here
            pool = range(self.at("models/Chain2CpuAdd") - 0x2000, self.at("models/ChainPlaceGuard") + 0x1000)
            others = [h for h in self.hits(rb"\x81\xfa\xff\xff\x00\x00") if h in pool and not any(0 < self.at(n) - h < 8 for n in GUARDS)]
            others = [h - h % 16 for h in others]  # where the function begins: the three small reads keep the pool's address first
            self.assertEqual(len(others), 5)
            for function in others:
                first = next(self.cs.disasm(self.image.img[function:function + 16], function))
                self.assertIn((first.mnemonic, first.op_str), (("cmp", "edx, 0xffff"), ("mov", "r8, rcx")), hex(function))
                self.assertTrue(self.named_nowhere(function), hex(function))
            callers = self.calls_to(readers[0])
            self.assertEqual(sum(others[1] < c < others[1] + 0x100 for c in callers), 1)
            # the same size in 4-byte steps: four of the five, and the queue's, which walks the places of its own list
            steps = [u for u in self.hits(rb"[\x48-\x4f]\x69[\xc0-\xff]\x40\x14\x00\x00")]
            self.assertEqual(len(steps), 6)
            self.assertEqual([sum(f < u < f + 0x40 for u in steps) for f in others], [1, 0, 1, 1, 1])
            read = self.at("models/ChainReadGuard")
            self.assertEqual(sum(read < c < read + 0x100 for c in callers), 1)
            if steam == LATEST:
                self.assertEqual(callers, [0x12131C6, 0x12135CA, 0x1213A40, 0x1213F62, 0x1214FE9, 0x1215376])
            # sizes for memory: the constructor and two more, a number of blocks and never a place
            sizes = [u for u in left if b"\x4c\x8d\x4c\x24" in self.image.img[u + 7:u + 12]]
            self.assertEqual(len(sizes), 3)
            left.difference_update(sizes)
            # the queue's: a 16-bit place out of its own table, compared as 16 bits, so 0xffff is all there is above the places
            self.assertEqual(len(left), 6)
            for u in left:
                before = self.image.img[u - 0x80:u]
                self.assertTrue(re.search(rb"\x66\x3b[\xc0-\xff]", before) and b"\xff\xff\x00\x00" in before, hex(u))
            if steam == LATEST:
                self.assertEqual(sorted(left), [0x121423B, 0x1215599, 0x1215AA2, 0x1215D65, 0x1215F75, 0x1216C68])
                self.assertEqual(readers, [0x1214B50, 0x1214C80, 0x1214DC0])
                self.assertEqual(others, [0x12106F0, 0x1213550, 0x1214AC0, 0x1214B00, 0x1214F00])

        def test_two_scenes_set_up_a_pool(self):
            img, room = self.image.img, self.at(ROOM[0])
            setting = next(self.cs.disasm(img[room - 4:room + 4], room - 4))
            self.assertEqual(setting.op_str, "dword ptr [rsp + 0x78], 1")
            handed = img.index(b"\x4c\x8d\x44\x24\x40", room, room + 0x400)  # lea r8, [rsp + 0x40]: the settings
            call = img.index(b"\xe8", handed, handed + 0x40)
            setup = call + 5 + int.from_bytes(img[call + 1:call + 5], "little", signed=True)
            others = [c for c in self.calls_to(setup) if c != call]
            self.assertEqual(len(others), 1)
            world = img[others[0] - 0x140:others[0]]
            self.assertIn(b"\xc7\x45\xf8\x10\x00\x00\x00", world)  # dword [rbp - 8] = 16
            self.assertIn(b"\x4c\x8d\x45\xc0", world)  # lea r8, [rbp - 0x40]: the same field, 0x38 into the settings
            made = self.hits(rb"\x41\x8b\x55\x34\x49\x8b\x0c\x24\xe8")  # the number of blocks as the scene's constructor hands it on
            self.assertEqual(len(made), 1)
            pool = made[0] + 13 + int.from_bytes(img[made[0] + 9:made[0] + 13], "little", signed=True)
            self.assertEqual(self.calls_to(pool), [made[0] + 8])

        def test_a_changed_pattern_turns_it_off(self):
            for name, symbol in self.doc["symbols"].items():
                pattern = HOLE.sub(lambda m: "??" if m[1] == "d8" else "?? ?? ?? ??", symbol["find"][0]["pattern"])
                hits = self.image.find(pattern, limit=256)
                begin = self.at(name) - symbol["find"][0].get("offset", 0) if not name.startswith("@") else None
                hits = [h for h in hits if begin is None or h == begin]
                self.assertEqual(len(hits), 1, name)
                _, _, features = Resolver(with_bytes(self.image, {hits[0]: self.image.img[hits[0]] ^ 0xFF}), self.doc).run()
                self.assertFalse(features.get(FEATURE), name)

    FigureLines.__name__ = FigureLines.__qualname__ = f"FigureLines_{steam}"
    return FigureLines


def load_tests(loader, _tests, _pattern):
    suite = unittest.TestSuite()
    for want, (steam, path) in CLIENTS.items():
        sha = hashlib.sha256(path.read_bytes()).hexdigest()  # a client that isn't there is an error, never a pass
        if sha != want:
            raise AssertionError(f"{path}: sha256 {sha}, expected {want}")
        suite.addTests(loader.loadTestsFromTestCase(make_case(steam, path)))
    return suite


if __name__ == "__main__":
    unittest.main()
