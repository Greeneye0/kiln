#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Held items on an unevenly scaled body (body-width-attach) sigdb verification on every measured client binary.

python3 -I native/services/visuals/tests/body_attach_sigdb_test.py

Verifies visuals.body_attach (client.d/body-attach.json) on all 6 measured clients:
  - attach/SlotAttachmentCompute, attach/SlotWorldTap, @attach/SlotWorld.call, @attach/SlotMatrix.copy, speed/SlotToWorld
    resolve; attach/compute.matrix_local is 0x20 (two votes)
  - the split call: lea r8,[rbx+8]; mov rcx,r14; lea rdx,[rsp+0x20]; call speed/SlotToWorld; test al,al; jne -> the tap
    (the only way into the tap's block); the tap is mov rdx,rdi; mov rcx,r14; call (the offset step) and nothing else in
    the step jumps into its first 6 bytes (the link's patch)
  - r14 is not written between the call and the tap, and rsp does not move (the event's transform and stack are the call's)
  - SlotToWorld writes the orientation at +0x18 and the scale at +0x28 of its first argument (keen::WorldTransform), takes
    the 3x4 rows at +0/+0xc/+0x18 and the translation at +0x24
  - SlotToWorld (0x166 bytes) and its split decode to the same instructions on all six clients (addresses masked)
  - 1-byte mutations (the jne's target, the matrix_local displacement, the split call's target, the slot copy, the step's
    prologue) turn visuals.body_attach off cleanly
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
sys.path.insert(0, str(ROOT / "tools" / "sigport"))
from capstone import CS_ARCH_X86, CS_MODE_64, Cs  # noqa: E402
from capstone.x86_const import X86_OP_IMM, X86_OP_MEM, X86_OP_REG  # noqa: E402
from peimg import Image  # noqa: E402
from sides import merged  # noqa: E402
from sigdb_check import Resolver  # noqa: E402

BIN = Path("/mnt/Dongus/kiln-wave/sfi/out/binaries")
CLIENTS = {
    "5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77": (26430625, BIN / "client-26430625/enshrouded.exe"),
    "9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c": (27054636, BIN / "client-27054636/enshrouded.exe"),
    "20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d": (27063612, BIN / "client-27063612/enshrouded.exe"),
    "12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33": (27093864, BIN / "client-27093864/enshrouded.exe"),
    "598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6": (27234833, BIN / "client-27234833/enshrouded.exe"),
    "189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478": (27410447, BIN / "client-27410447/enshrouded.exe"),
}
# 27410447's addresses, from the resolver (docs/re/character-editor-body.md 5)
WANT = {
    27410447: {"attach/SlotAttachmentCompute": 0x3254F0, "attach/SlotWorldTap": 0x32575B, "speed/SlotToWorld": 0xFA4350},
    27234833: {"attach/SlotAttachmentCompute": 0x3254F0, "attach/SlotWorldTap": 0x32575B, "speed/SlotToWorld": 0xFA4280},
    27093864: {"attach/SlotAttachmentCompute": 0x325400, "attach/SlotWorldTap": 0x32566B, "speed/SlotToWorld": 0xFA3F50},
    27063612: {"attach/SlotAttachmentCompute": 0x3252D0, "attach/SlotWorldTap": 0x32553B, "speed/SlotToWorld": 0xFA36C0},
    27054636: {"attach/SlotAttachmentCompute": 0x3252D0, "attach/SlotWorldTap": 0x32553B, "speed/SlotToWorld": 0xFA2BE0},
    26430625: {"attach/SlotAttachmentCompute": 0x3215E0, "attach/SlotWorldTap": 0x32184B, "speed/SlotToWorld": 0xF80010},
}
FEATURE = "visuals.body_attach"
STEP_SIZE = 709  # the step's scope (0x2c5 bytes: it ends at +0x2c5 on every build)
SPLIT_CALL = "4C 8D 43 08 49 8B CE 48 8D 54 24 20 E8"
COPY = "80 7F 2A 00 0F 10 44 C3 20 0F 11 44 24 20"
_shapes = {}


def subdoc(doc, features):
    symbols, pending, constants = {}, [], {}
    for f in features:
        pending += doc["features"][f]["symbols"]
        constants.update({n: doc["constants"].get(n, {}) for n in doc["features"][f]["constants"]})
    while pending:
        name = pending.pop()
        if name in symbols or name not in doc["symbols"]:
            continue
        symbols[name] = doc["symbols"][name]
        pending += [f["scope"]["symbol"] for f in doc["symbols"][name]["find"] if "scope" in f]
    return {"symbols": symbols, "constants": constants, "features": {f: doc["features"][f] for f in features}}


def flip_byte(image, rva):
    raw = bytearray(image.img)
    raw[rva] ^= 0xFF
    out = copy.copy(image)
    out.img = bytes(raw)
    tva, vsz = out.sections[".text"]
    out.text = out.img[tva:tva + vsz]
    return out


def shape(cs, image, start, size):
    """The function's instructions with addresses and displacements masked (equal code, other addresses)."""
    out = []
    for i in cs.disasm(image.img[start:start + size], start):
        out.append(re.sub(r"0x[0-9a-f]{5,}", "X", f"{i.mnemonic} {i.op_str}"))
    return out


def make_case(steam, path):
    class BodyAttachSigdb(unittest.TestCase):
        @classmethod
        def setUpClass(cls):
            cls.image = Image(path)
            cls.doc = subdoc(merged(ROOT / "sigdb/symbols/client.json"), (FEATURE,))
            cls.symbols, cls.constants, cls.features = Resolver(cls.image, cls.doc).run()
            cls.cs = Cs(CS_ARCH_X86, CS_MODE_64)
            cls.cs.detail = True
            cls.cs.skipdata = True

        def rva(self, name):
            r = self.symbols.get(name, {})
            self.assertTrue(r.get("ok"), f"client-{steam}: {name} unresolved: {r.get('error')}")
            return r["rva"]

        def insns(self, start, size):
            return [i for i in self.cs.disasm(self.image.img[start:start + size], start) if i.mnemonic != ".byte"]

        def test_feature_symbols_and_constant(self):
            self.assertTrue(self.features.get(FEATURE), f"client-{steam}: {FEATURE} off")
            for name, want in WANT[steam].items():
                self.assertEqual(self.rva(name), want, f"client-{steam}: {name}")
            for probe in ("@attach/SlotWorld.call", "@attach/SlotMatrix.copy"):
                self.assertTrue(self.symbols.get(probe, {}).get("ok"), f"client-{steam}: {probe}")
            self.assertEqual(self.constants.get("attach/compute.matrix_local", {}).get("value"), 0x20)

        def test_split_call_and_its_success_branch(self):
            step, tap, s2w = self.rva("attach/SlotAttachmentCompute"), self.rva("attach/SlotWorldTap"), self.rva("speed/SlotToWorld")
            hits = self.image.find(SPLIT_CALL, limit=4)
            inside = [h for h in hits if step <= h < step + STEP_SIZE]
            self.assertEqual(len(inside), 1, f"client-{steam}: one split call in the step")
            code = self.insns(inside[0], 32)
            self.assertEqual([i.mnemonic for i in code[:6]], ["lea", "mov", "lea", "call", "test", "jne"])
            self.assertEqual(code[1].op_str, "rcx, r14")
            self.assertEqual(code[2].op_str, "rdx, [rsp + 0x20]")
            self.assertEqual(code[3].operands[0].imm, s2w, f"client-{steam}: the call is SlotToWorld")
            self.assertEqual(code[4].op_str, "al, al")
            self.assertEqual(code[5].operands[0].imm, tap, f"client-{steam}: the jne lands on the tap")
            # the tap's block: mov rdx,rdi; mov rcx,r14; call (the offset step)
            t = self.insns(tap, 16)
            self.assertEqual([(i.mnemonic, i.op_str) for i in t[:2]], [("mov", "rdx, rdi"), ("mov", "rcx, r14")])
            self.assertEqual(t[2].mnemonic, "call")
            # the link's patch (6 bytes from the tap) is no branch target anywhere in the step but its own start
            for i in self.insns(step, STEP_SIZE):
                if (i.mnemonic.startswith("j") or i.mnemonic == "call") and i.operands and i.operands[0].type == X86_OP_IMM:
                    self.assertFalse(tap < i.operands[0].imm < tap + 6, f"client-{steam}: branch into the patch at {i.address:#x}")
            # between the call and the tap only test/jne run on this path: r14 and rsp are the call's
            between = self.insns(code[4].address, code[5].address + code[5].size - code[4].address)
            for i in between:
                self.assertNotIn("r14", i.op_str)
                self.assertNotIn("rsp", i.op_str)

        def test_slot_to_world_layout(self):
            s2w = self.rva("speed/SlotToWorld")
            code = self.insns(s2w, 0x166)
            saw = {"orient": False, "scale": False, "rows": set(), "translation": False}
            for i in code:
                ops = i.operands
                if i.mnemonic == "add" and i.op_str == "rcx, 0x18":
                    saw["orient"] = True  # the split's first argument: &out->orientation
                if i.mnemonic in ("movsd", "mov") and len(ops) == 2 and ops[0].type == X86_OP_MEM:
                    m = ops[0].mem
                    if self.cs.reg_name(m.base) == "rbx" and m.disp in (0x28, 0x30):
                        saw["scale"] = True
                if len(ops) == 2 and ops[1].type == X86_OP_MEM:
                    m = ops[1].mem
                    if self.cs.reg_name(m.base) == "rdx" and m.disp in (0x0, 0xC, 0x18):
                        saw["rows"].add(m.disp)
                    if self.cs.reg_name(m.base) == "rdi" and m.disp == 0x24:
                        saw["translation"] = True
            self.assertTrue(saw["orient"] and saw["scale"] and saw["translation"], f"client-{steam}: {saw}")
            self.assertTrue({0x0, 0xC, 0x18} <= saw["rows"], f"client-{steam}: the three rows {saw['rows']}")

        def test_same_split_on_every_client(self):
            s2w = self.rva("speed/SlotToWorld")
            code = self.insns(s2w, 0xD0)
            split = [i for i in code if i.mnemonic == "call"][0].operands[0].imm
            got = (shape(self.cs, self.image, s2w, 0x166), shape(self.cs, self.image, split, 0x990))
            _shapes.setdefault("first", (steam, got))
            first_steam, first = _shapes["first"]
            self.assertEqual(got[0], first[0], f"client-{steam}: SlotToWorld differs from client-{first_steam}")
            self.assertEqual(got[1], first[1], f"client-{steam}: the split differs from client-{first_steam}")

        def test_mutations_turn_feature_off(self):
            # The tap's address is pinned by the jne's capture (a changed byte at the tap itself leaves it captured there,
            # which is where the success branch starts whatever its first instruction is).
            step = self.rva("attach/SlotAttachmentCompute")
            call = [h for h in self.image.find(SPLIT_CALL, limit=4) if step <= h < step + STEP_SIZE][0]
            copy_at = [h for h in self.image.find(COPY, limit=4) if step <= h < step + STEP_SIZE]
            self.assertEqual(len(copy_at), 1, f"client-{steam}: one slot matrix copy in the step")
            for at, what in ((call + 21, "the jne's target"), (call + 11, "matrix_local"), (call + 13, "the split call's target"),
                             (copy_at[0] + 2, "the copy's ignoreOrientation test"), (step + 3, "the step's prologue")):
                _, _, feats = Resolver(flip_byte(self.image, at), self.doc).run()
                self.assertFalse(feats.get(FEATURE), f"client-{steam}: flipping {what} left {FEATURE} on")

    BodyAttachSigdb.__name__ = f"BodyAttachSigdb_client_{steam}"
    return BodyAttachSigdb


def load_tests(loader, tests, pattern):
    suite = unittest.TestSuite()
    found = 0
    for want_sha, (steam, path) in CLIENTS.items():
        if not path.is_file():
            continue
        sha = hashlib.sha256(path.read_bytes()).hexdigest()
        assert sha == want_sha, f"{path}: sha mismatch {sha} != {want_sha}"
        suite.addTests(loader.loadTestsFromTestCase(make_case(steam, path)))
        found += 1
    if found == 0:
        raise unittest.SkipTest("no measured game binaries present")
    return suite


if __name__ == "__main__":
    unittest.main(verbosity=2)
