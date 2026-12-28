#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The figure of the game's own character preview (visuals.body_preview) on every measured client.

python3 -I native/services/visuals/tests/preview_shape_sigdb_test.py [--bin-dir <dir>]

Verifies sigdb/symbols/client.d/body-preview.json:
  - the feature is on, with the offsets the reverse engineering read (docs/re/bone-layer.md)
  - the scene captured there is the one preview/Factory leaves in the preview (preview/instance.scene)
  - the finished joints go through the same submit as a character's in the world (@anim/PoseSubmitThunk), so a pose handle
    names a pose record the same way
  - a flipped byte at either site turns the feature off
Static in-memory PE inspection only (nothing launched or written).
"""
import copy
import hashlib
import os
import struct
import sys
import unittest
from pathlib import Path

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools" / "sigport"))
from capstone import CS_ARCH_X86, CS_MODE_64, Cs  # noqa: E402
from capstone.x86_const import X86_OP_MEM, X86_REG_R15, X86_REG_RSI  # noqa: E402
from peimg import Image  # noqa: E402
from sides import merged  # noqa: E402
from sigdb_check import Resolver, parse  # noqa: E402

FEATURE = "visuals.body_preview"
SUBMIT, GRAPH, THUNK = "@preview/Update.figure_submit", "@preview/Update.figure_graph", "@anim/PoseSubmitThunk"
CLIENTS = {
    "5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77": 26430625,
    "9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c": 27054636,
    "20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d": 27063612,
    "12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33": 27093864,
    "598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6": 27234833,
    "189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478": 27410447,
}
WANT = {"preview/figure.graph": 0xD8, "preview/figure.pose": 0xF8, "preview/figure.scene": 0x20, "preview/options.valid": 0x8D0}


def bin_dir():
    if "--bin-dir" in sys.argv:
        at = sys.argv.index("--bin-dir")
        chosen = Path(sys.argv[at + 1])
        del sys.argv[at:at + 2]
        return chosen
    if "KILN_GAME_EXES" in os.environ:
        return Path(os.environ["KILN_GAME_EXES"])
    return Path.home() / "kiln-runner/game-exes/sfi-binaries"


BINS = bin_dir()


def subdoc(doc):
    symbols, pending = {}, [*doc["features"][FEATURE]["symbols"], THUNK, "anim/PoseSubmit"]
    while pending:
        name = pending.pop()
        if name in symbols or name not in doc["symbols"]:
            continue
        symbols[name] = doc["symbols"][name]
        pending += [f["scope"]["symbol"] for f in doc["symbols"][name]["find"] if "scope" in f]
    constants = {n: doc["constants"].get(n, {}) for n in (*doc["features"][FEATURE]["constants"], "preview/play.prefix",
                                                         "preview/instance.scene", "anim/render_scene.poses")}
    return {"symbols": symbols, "constants": constants, "features": {FEATURE: doc["features"][FEATURE]}}


def flip_byte(image, rva):
    raw = bytearray(image.img)
    raw[rva] ^= 0xFF
    out = copy.copy(image)
    out.img = bytes(raw)
    tva, vsz = out.sections[".text"]
    out.text = out.img[tva:tva + vsz]
    return out


def client_case(steam, path):
    class PreviewShape(unittest.TestCase):
        @classmethod
        def setUpClass(cls):
            cls.image = Image(path)
            cls.doc = subdoc(merged(ROOT / "sigdb/symbols/client.json"))
            cls.resolver = Resolver(cls.image, cls.doc)
            cls.symbols, cls.constants, cls.features = cls.resolver.run()

        def site(self, name):
            rx, _, _ = parse(self.doc["symbols"][name]["find"][0]["pattern"])
            hits = self.resolver.scan(rx, self.resolver.text_lo, self.resolver.text_hi)
            self.assertEqual(len(hits), 1, f"client-{steam}: {name} hit count")
            return hits[0]

        def test_the_feature_and_its_offsets(self):
            self.assertTrue(self.features.get(FEATURE), f"client-{steam}: {FEATURE} off")
            for name, value in WANT.items():
                self.assertEqual(self.constants[name].get("value"), value, f"client-{steam}: {name}")
            self.assertEqual(self.constants["preview/figure.scene"]["value"], self.constants["preview/instance.scene"]["value"])

        def test_subject_comes_from_local_producer_and_survives_the_copy(self):
            ret = self.symbols["preview/LocalAppearancePrefixRet"]["rva"]
            self.assertEqual(self.image.img[ret - 5], 0xE8)
            self.assertEqual(ret + struct.unpack_from("<i", self.image.img, ret - 4)[0], self.symbols["preview/AppearancePrefix"]["rva"])
            self.assertEqual(self.constants["preview/play.prefix_bytes"]["value"], 24 * 0x58)
            self.assertEqual(self.constants["preview/prefix.stride"]["value"], 0x58)
            self.assertEqual(self.constants["preview/prefix.base"]["value"] + self.constants["preview/prefix.flag_disp"]["value"], 0x54)
            # Last directly addressed byte in each record is the flag. The two bytes at +56 and +57 are padding.
            decoder = Cs(CS_ARCH_X86, CS_MODE_64)
            decoder.detail = True
            for name, size, reg, base, start, step in (
                ("preview/AppearancePrefix", 1712, X86_REG_RSI, 0x50, "add rsi, 0x50", "add rsi, 0x58"),
                ("preview/Update", 4815, X86_REG_R15, 0x54, "lea r15, [rbp + ", "add r15, 0x58"),
            ):
                at = self.symbols[name]["rva"]
                insns = list(decoder.disasm(self.image.img[at:at + size], at))
                begin = next(i for i, op in enumerate(insns) if f"{op.mnemonic} {op.op_str}".startswith(start))
                end = next(i for i, op in enumerate(insns) if f"{op.mnemonic} {op.op_str}" == step)
                accessed = [base + a.mem.disp + a.size - 1 for op in insns[begin:end] for a in op.operands
                            if a.type == X86_OP_MEM and a.mem.base == reg and op.mnemonic != "lea"]
                self.assertEqual(max(accessed), 0x54, f"client-{steam}: {name}")

        def test_the_joints_go_through_the_worlds_submit(self):
            at = self.site(SUBMIT)
            call = self.image.img.index(b"\xE8", at + 16)
            target = call + 5 + struct.unpack_from("<i", self.image.img, call + 1)[0]
            self.assertEqual(target, self.site(THUNK), f"client-{steam}: another submit")

        def test_a_changed_byte_turns_it_off(self):
            for name in (SUBMIT, GRAPH):
                _, _, features = Resolver(flip_byte(self.image, self.site(name)), self.doc).run()
                self.assertFalse(features.get(FEATURE), f"client-{steam}: flipping {name} left {FEATURE} on")

    PreviewShape.__name__ = f"PreviewShapeSigdb_client_{steam}"
    return PreviewShape


def load_tests(loader, tests, pattern):
    suite = unittest.TestSuite()
    found = 0
    for want_sha, steam in CLIENTS.items():
        path = BINS / f"client-{steam}/enshrouded.exe"
        if not path.is_file():
            continue
        sha = hashlib.sha256(path.read_bytes()).hexdigest()
        assert sha == want_sha, f"{path}: sha mismatch {sha} != {want_sha}"
        suite.addTests(loader.loadTestsFromTestCase(client_case(steam, path)))
        found += 1
    if found == 0:
        raise unittest.SkipTest("no measured game binaries present")
    return suite


if __name__ == "__main__":
    unittest.main(verbosity=2)
