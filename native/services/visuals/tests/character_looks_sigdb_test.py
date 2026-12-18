#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""kiln.visuals' character look links in the client's body render worker, on every measured client.

python3 -I native/services/visuals/tests/character_looks_sigdb_test.py [--exe <enshrouded.exe> ...]

sigdb/symbols/client.d/character-looks.json pins two mid links in body/EquipmentWorker (docs/re/character-editor-body.md
2.1) and the frame offsets kiln.visuals writes through:
  - looks/BodyColorsTap (feature visuals.body_colors): after the worker's three colour preset lookups, where the paths
    with and without a CharacterSetup meet. The skin colour is at [rbp + looks/worker.skin_local], the eyebrow and eye
    colours at [rsp + looks/worker.eyebrow_local] and [rsp + looks/worker.eye_local]; the per-slot loop reads them from
    there and nothing stores to them in between, so a colour written at the link is what every body slot draws.
  - looks/HairGradientTap (feature visuals.hair_colors): after body/GradientLookup in the hair and beard branch; eax is
    the texture handle the next call (body/InstanceGradientThunk) binds as its third argument; the slot index is the low
    byte of [rsp + looks/worker.slot_local] and the registry the lookup took is [r15 + looks/worker.gradients].
Per build and from the executable's own bytes this test proves both features resolve with the expected values, checks
the facts again by decoding the worker with Capstone (not by the patterns), proves that no branch lands inside the bytes
a link replaces, and flips one captured byte to show each feature turns off. Requires Capstone. Mutations change an
in-memory PE image only; nothing is launched or written. A build whose exe is not on this machine is skipped.
"""
import argparse
import copy
import hashlib
import sys
import unittest
from pathlib import Path

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools" / "sigport"))
from capstone import CS_ARCH_X86, CS_MODE_64, Cs  # noqa: E402
from capstone.x86_const import X86_OP_IMM, X86_OP_MEM, X86_OP_REG  # noqa: E402
from peimg import Image  # noqa: E402
from sides import merged  # noqa: E402
from sigdb_check import Resolver, parse  # noqa: E402

BIN = Path("/mnt/Dongus/kiln-wave/sfi/out/binaries")
BUILDS = {
    "5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77": (26430625, BIN / "client-26430625/enshrouded.exe"),
    "9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c": (27054636, BIN / "client-27054636/enshrouded.exe"),
    "20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d": (27063612, BIN / "client-27063612/enshrouded.exe"),
    "12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33": (27093864, BIN / "client-27093864/enshrouded.exe"),
    "598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6": (27234833, BIN / "client-27234833/enshrouded.exe"),
    "189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478": (27410447, BIN / "client-27410447/enshrouded.exe"),
}
FEATURES = ("visuals.body_colors", "visuals.hair_colors")
CONSTANTS = {
    "body/setup.hair_color": 0x14, "body/setup.beard_color": 0x18, "body/setup.skin_color": 0x1C,
    "body/setup.eyebrow_color": 0x20, "body/setup.eye_color": 0x24, "body/slot.hair": 1, "body/slot.beard": 3,
    "looks/worker.skin_local": 0x608, "looks/worker.eyebrow_local": 0x48, "looks/worker.eye_local": 0x4C,
    "looks/worker.setup": 0x20, "looks/worker.slot_local": 0x30, "looks/worker.gradients": 0x70,
}
WORKER_SIZE = 1792
MID_LINK_BYTES = 5  # a mid link replaces at least a rel32 jmp's five bytes, in whole instructions


def subdoc(doc, features):
    """The definitions the features need alone (their names, the scopes those use, the constants they capture)."""
    symbols, pending, constants = {}, [], {}
    for f in features:
        pending += doc["features"][f]["symbols"]
        constants.update({n: doc["constants"].get(n, {}) for n in doc["features"][f]["constants"]})
    while pending:
        name = pending.pop()
        if name in symbols:
            continue
        if name not in doc["symbols"]:
            hole = "{" + name + ":rel32}"
            pending += [n for n, d in doc["symbols"].items() if any(hole in f["pattern"] for f in d.get("find", []))]
            continue
        symbols[name] = doc["symbols"][name]
        pending += [f["scope"]["symbol"] for f in doc["symbols"][name]["find"] if "scope" in f]
    return {"symbols": symbols, "constants": constants, "features": {f: doc["features"][f] for f in features}}


def changed(image, at, data):
    raw = bytearray(image.img)
    raw[at:at + len(data)] = data
    out = copy.copy(image)
    out.img = bytes(raw)
    return out


def cases(path, sha):
    steam, _ = BUILDS[sha]

    class CharacterLooksSigdb(unittest.TestCase):
        @classmethod
        def setUpClass(cls):
            cls.image = Image(path)
            cls.doc = subdoc(merged(ROOT / "sigdb/symbols/client.json"), FEATURES)
            cls.symbols, cls.constants, cls.features = Resolver(cls.image, cls.doc).run()
            cls.cs = Cs(CS_ARCH_X86, CS_MODE_64)
            cls.cs.detail = True
            cls.cs.skipdata = True
            worker = cls.symbols["body/EquipmentWorker"]["rva"]
            cls.worker = [i for i in cls.cs.disasm(cls.image.img[worker:worker + WORKER_SIZE], worker)
                          if i.mnemonic != ".byte"]
            cls.at = {i.address: k for k, i in enumerate(cls.worker)}

        def rva(self, name):
            r = self.symbols.get(name, {})
            self.assertTrue(r.get("ok"), f"{steam}: {name}: {r}")
            return r["rva"]

        def reg(self, op):
            return self.cs.reg_name(op.reg) if op.type == X86_OP_REG else None

        def frame_op(self, op, base, disp):
            return (op.type == X86_OP_MEM and op.mem.base and self.cs.reg_name(op.mem.base) == base and
                    op.mem.index == 0 and op.mem.disp == disp)

        def replaced(self, tap):
            """The addresses a mid link at `tap` overwrites (whole instructions covering MID_LINK_BYTES)."""
            k = self.at[tap]
            end = tap
            while end - tap < MID_LINK_BYTES:
                end += self.worker[k].size
                k += 1
            return tap, end

        def test_both_features_resolve_with_the_expected_values(self):
            for f in FEATURES:
                self.assertTrue(self.features.get(f), f"{steam}: {f} is off: " + str({
                    n: r for n, r in self.symbols.items() if not r.get("ok")}) + str({
                    n: r for n, r in self.constants.items() if not r.get("ok")}))
            for name, want in CONSTANTS.items():
                self.assertEqual(self.constants.get(name, {}).get("value"), want, f"{steam}: {name}")

        def test_the_colour_link_follows_the_three_stores_and_precedes_every_read(self):
            tap = self.rva("looks/BodyColorsTap")
            self.assertIn(tap, self.at, f"{steam}: the link is on an instruction boundary")
            skin = ("rbp", CONSTANTS["looks/worker.skin_local"])
            eyebrow = ("rsp", CONSTANTS["looks/worker.eyebrow_local"])
            eye = ("rsp", CONSTANTS["looks/worker.eye_local"])
            stores, reads = {skin: [], eyebrow: [], eye: []}, {skin: [], eyebrow: [], eye: []}
            for i in self.worker:
                if i.mnemonic != "mov" or len(i.operands) != 2:
                    continue
                for local in stores:
                    if self.frame_op(i.operands[0], *local):
                        stores[local].append(i.address)
                    if self.frame_op(i.operands[1], *local):
                        reads[local].append(i.address)
            for local in stores:
                # two stores each (the lookup's result, or 0xffffffff without a CharacterSetup), both before the link
                self.assertGreaterEqual(len(stores[local]), 2, f"{steam}: {local} stores")
                self.assertTrue(all(a < tap for a in stores[local]), f"{steam}: {local} stored after the link")
                self.assertTrue(reads[local] and all(a > tap for a in reads[local]), f"{steam}: {local} read before it")
            # both paths reach the link: the lookup path jumps to it, the other falls through
            jumps = [i for i in self.worker if i.mnemonic == "jmp" and i.operands[0].type == X86_OP_IMM and
                     i.operands[0].imm == tap]
            self.assertEqual(len(jumps), 1, f"{steam}: one jump to the link")
            prev = self.worker[self.at[tap] - 1]
            self.assertTrue(self.frame_op(prev.operands[0], *eye) and self.reg(prev.operands[1]) == "edx",
                            f"{steam}: the fall-through stores the default eye colour")
            # r15's CharacterSetup pointer is the one the worker tests before each lookup
            setup = CONSTANTS["looks/worker.setup"]
            tests = [i for i in self.worker if i.mnemonic == "mov" and i.op_str == f"rcx, qword ptr [r15 + {setup:#x}]"]
            self.assertGreaterEqual(len(tests), 3, f"{steam}: CharacterSetup at [r15 + {setup:#x}]")

        def test_the_gradient_link_sits_between_the_lookup_and_the_bind(self):
            tap = self.rva("looks/HairGradientTap")
            self.assertIn(tap, self.at, f"{steam}: the link is on an instruction boundary")
            k = self.at[tap]
            call = self.worker[k - 1]
            self.assertEqual((call.mnemonic, call.operands[0].imm), ("call", self.rva("body/GradientLookup")),
                             f"{steam}: the instruction before the link calls body/GradientLookup")
            arg = self.worker[k - 2]
            gradients = CONSTANTS["looks/worker.gradients"]
            self.assertEqual((arg.mnemonic, arg.op_str), ("mov", f"rcx, qword ptr [r15 + {gradients:#x}]"),
                             f"{steam}: the registry argument")
            after = self.worker[k:k + 4]
            self.assertIn(("mov", "r8d, eax"), [(i.mnemonic, i.op_str) for i in after], f"{steam}: eax -> r8d")
            bind = next(i for i in after if i.mnemonic == "call")
            self.assertEqual(bind.operands[0].imm, self.rva("body/InstanceGradientThunk"), f"{steam}: the bind")
            for i in after[:after.index(bind)]:
                self.assertFalse(len(i.operands) == 2 and self.reg(i.operands[0]) in ("eax", "rax"),
                                 f"{steam}: eax is not changed before the bind")
            slot = CONSTANTS["looks/worker.slot_local"]
            reloads = [i for i in self.worker if i.address < tap and i.mnemonic == "mov" and
                       i.op_str == f"rax, qword ptr [rsp + {slot:#x}]"]
            self.assertTrue(reloads, f"{steam}: the slot index at [rsp + {slot:#x}]")

        def test_no_branch_lands_inside_the_replaced_bytes(self):
            targets = [i.operands[0].imm for i in self.worker
                       if (i.mnemonic.startswith("j") or i.mnemonic == "call") and i.operands and
                       i.operands[0].type == X86_OP_IMM]
            for name in ("looks/BodyColorsTap", "looks/HairGradientTap"):
                lo, hi = self.replaced(self.rva(name))
                inside = [hex(t) for t in targets if lo < t < hi]
                self.assertEqual(inside, [], f"{steam}: {name} [{lo:#x}, {hi:#x}) is a branch target inside")

        def test_a_changed_byte_turns_its_feature_off(self):
            for tap, capture, feature in (
                ("looks/BodyColorsTap", "looks/worker.eye_local", "visuals.body_colors"),
                ("looks/BodyColorsTap", "looks/worker.skin_local", "visuals.body_colors"),
                ("looks/HairGradientTap", "looks/worker.slot_local", "visuals.hair_colors"),
                ("looks/HairGradientTap", "body/slot.beard", "visuals.hair_colors"),
            ):
                find = self.doc["symbols"][tap]["find"][0]
                rx, holes, _ = parse(find["pattern"])
                lo = self.rva(find["scope"]["symbol"])
                hits = Resolver(self.image, {}).scan(rx, lo, lo + find["scope"]["size"])
                self.assertEqual(len(hits), 1, f"{steam}: {tap} is not unique")
                at = hits[0] + next(off for name, _, off in holes if name == capture)
                _, _, after = Resolver(changed(self.image, at, bytes([self.image.img[at] ^ 1])), self.doc).run()
                self.assertFalse(after.get(feature), f"{steam}: flipping {capture} in {tap} left {feature} on")

    CharacterLooksSigdb.__name__ = f"CharacterLooksSigdb_{steam}"
    CharacterLooksSigdb.__qualname__ = CharacterLooksSigdb.__name__
    return CharacterLooksSigdb


def load(exes):
    suite = unittest.TestSuite()
    given = {hashlib.sha256(Path(e).read_bytes()).hexdigest(): Path(e) for e in exes}
    for sha, (steam, default) in BUILDS.items():
        path = given.get(sha) if exes else default
        if path is None or not path.is_file():
            if exes:
                continue
            suite.addTest(unittest.FunctionTestCase(lambda b=steam, p=default: (_ for _ in ()).throw(
                unittest.SkipTest(f"client {b}: {p} is not on this machine"))))
            continue
        suite.addTests(unittest.defaultTestLoader.loadTestsFromTestCase(cases(path, sha)))
    return suite


if __name__ == "__main__":
    ap = argparse.ArgumentParser()
    ap.add_argument("--exe", action="append", default=[], help="a measured client exe (default: the six under " + str(BIN) + ")")
    args = ap.parse_args()
    result = unittest.TextTestRunner(verbosity=1).run(load(args.exe))
    sys.exit(0 if result.wasSuccessful() else 1)
