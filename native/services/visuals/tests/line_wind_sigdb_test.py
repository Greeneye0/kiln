#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Wind on swinging lines: what kiln.visuals hooks and calls for it, on the measured client binaries.

python3 -I native/services/visuals/tests/line_wind_sigdb_test.py

Verifies visuals.line_wind (client.d/line-wind.json):
  - the line update, the two setters and the breeze's direction resolve once each, at the addresses measured, with every offset
  - the game calls the update from one place and the setters from none; the setters take the place of the gravity's in the update's own calls
  - the setters write a line's three numbers and nothing else; the solver reads the same three fields
  - the update reads a line's first field as one byte, so the cook's mark behind it (tools/modelcook/cook/chains.py) changes nothing
  - a flipped byte in a pattern turns visuals.line_wind off, including the body of the direction function
  - the direct setter accepts the game's guard and the one installed by visuals.figure_lines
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
from body_physics_sigdb_test import BIN  # noqa: E402  # where the measured programs are
from capstone import CS_ARCH_X86, CS_MODE_64, Cs  # noqa: E402
from peimg import Image  # noqa: E402
from sides import merged  # noqa: E402
from sigdb_check import Resolver  # noqa: E402

CLIENTS = {
    "189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478": (27410447, BIN / "client-27410447/enshrouded.exe"),
}
# older clients: the same code with the same offsets (their addresses are not listed)
OLDER = ("26430625", "27054636", "27063612", "27093864", "27234833")
WANT = {
    27410447: {"models/ChainUpdate": 0xEE0B0, "models/ChainWindDirect": 0x1215EF0, "models/ChainWindQueued": 0x1215F40, "models/BreezeDirection": 0x100FF0},
}
# the gravity's setters and the solver (AVX2) on the same builds
GRAVITY = {27410447: (0x1215EA0, 0x1215D30)}
SOLVER = {27410447: (0x197E0, 0x1B6A8)}
CONSTANTS = {
    "models/data.chain": 0xE0, "models/chain.lines": 8, "models/chain.line_bytes": 0x8C, "models/inst.lines": 0xD0, "models/inst.line_count": 0xD8,
    "models/inst.line_record_bytes": 0x90, "models/render.time": 0x30, "models/render.line_queue": 0x9E8, "models/render.line_pool": 0x9E0,
    "models/line_queue.pool": 8, "models/line_queue.room": 0x840, "models/line_queue.slots": 0x57AD8,
    "models/pool.room": 0x30, "models/pool.blocks": 0x48,
    "visuals/inst.transform": 0x38,
}
FEATURE = "visuals.line_wind"
HOLE = re.compile(r"\{[^:{}]+:(\w+)\}")
FIELDS = (0x4200, 0x4700, 0x4780)  # a block's air speed, 32 lines each
UPDATE_BYTES = 0x864


def subdoc(doc, features):
    symbols, pending, constants = {}, [], {}
    for f in features:
        pending += doc["features"][f]["symbols"]
        constants.update({n: doc["constants"].get(n, {}) for n in doc["features"][f]["constants"]})
    # a constant another file captures needs the symbol that captures it
    pending += [n for n, s in doc["symbols"].items()
                if any(key in f.get("pattern", "") for key in ("{visuals/inst.transform:", "{models/pool.room:") for f in s["find"])]
    while pending:
        name = pending.pop()
        if name in symbols or name not in doc["symbols"]:
            continue
        symbols[name] = doc["symbols"][name]
        pending += [f["scope"]["symbol"] for f in doc["symbols"][name]["find"] if "scope" in f]
    return {"symbols": symbols, "constants": constants, "features": {f: doc["features"][f] for f in features}}


def pattern_bytes(find):
    return HOLE.sub(lambda m: "??" if m[1] == "d8" else "?? ?? ?? ??", find["pattern"])


def flip_byte(image, rva, mask=0xFF):
    raw = bytearray(image.img)
    raw[rva] ^= mask
    out = copy.copy(image)
    out.img = bytes(raw)
    tva, vsz = out.sections[".text"]
    out.text = out.img[tva:tva + vsz]
    return out


def make_case(steam, path):
    class LineWindSigdb(unittest.TestCase):
        @classmethod
        def setUpClass(cls):
            cls.image = Image(path)
            cls.doc = subdoc(merged(ROOT / "sigdb/symbols/client.json"), (FEATURE,))
            cls.symbols, cls.constants, cls.features = Resolver(cls.image, cls.doc).run()

        def calls_to(self, target):
            text, (tva, _) = self.image.text, self.image.sections[".text"]
            hits, at = [], text.find(b"\xe8")
            while at >= 0:
                if at + 5 <= len(text) and tva + at + 5 + int.from_bytes(text[at + 1:at + 5], "little", signed=True) == target:
                    hits.append(tva + at)
                at = text.find(b"\xe8", at + 1)
            return hits

        def test_feature_addresses_and_offsets(self):
            bad = {n: r.get("error") for n, r in self.symbols.items() if not r.get("ok")}
            self.assertTrue(self.features.get(FEATURE), f"client-{steam}: {FEATURE} off: {bad}")
            for name, want in WANT[steam].items():
                self.assertEqual(self.symbols[name]["rva"], want, f"client-{steam}: {name}")
            for name, want in CONSTANTS.items():
                self.assertEqual(self.constants[name]["value"], want, f"client-{steam}: {name}")

        def test_who_calls_them(self):
            want = WANT[steam]
            self.assertEqual(len(self.calls_to(want["models/ChainUpdate"])), 1)
            for name in ("models/ChainWindDirect", "models/ChainWindQueued"):
                self.assertEqual(self.calls_to(want[name]), [], f"client-{steam}: {name}: nothing in the game calls it")
                self.assertEqual(self.image.img.count((self.image.base + want[name]).to_bytes(8, "little")), 0, f"client-{steam}: {name}: no table names it")
            begin = want["models/ChainUpdate"]
            for gravity in GRAVITY[steam]:
                self.assertEqual(sum(begin <= c < begin + UPDATE_BYTES for c in self.calls_to(gravity)), 1, f"client-{steam}: the update sets the gravity")

        def test_the_setters_write_the_three_fields_the_solver_reads(self):
            cs = Cs(CS_ARCH_X86, CS_MODE_64)
            for name in ("models/ChainWindDirect", "models/ChainWindQueued"):
                at, size = WANT[steam][name], len(pattern_bytes(self.doc["symbols"][name]["find"][0]).split())  # the whole function
                code = list(cs.disasm(self.image.img[at:at + size], at))
                self.assertEqual(code[-1].mnemonic, "ret", name)
                writes = [i.op_str for i in code if i.mnemonic in ("mov", "movss") and i.op_str.startswith("dword ptr [")]
                self.assertEqual(sorted(int(w.split("]")[0].rsplit("+ ", 1)[1], 16) for w in writes), list(FIELDS), f"client-{steam}: {name}: {writes}")
                self.assertFalse([i for i in code if i.mnemonic == "call"], name)
            lo, hi = SOLVER[steam]
            reads = {f: 0 for f in FIELDS}
            for i in cs.disasm(self.image.img[lo:hi], lo):
                for f in FIELDS:
                    reads[f] += i.mnemonic == "vmovups" and i.op_str.endswith(f"+ {f:#x}]")
            self.assertEqual(reads, {f: 1 for f in FIELDS}, f"client-{steam}: the solver reads them once a block")

        def test_the_direction_is_a_leaf_of_constants(self):
            at = WANT[steam]["models/BreezeDirection"]
            code = list(Cs(CS_ARCH_X86, CS_MODE_64).disasm(self.image.img[at:at + 0x4A], at))
            stores = [i.op_str.split(",")[0] for i in code if i.op_str.startswith("dword ptr [rbx")]
            self.assertEqual(stores, ["dword ptr [rbx]", "dword ptr [rbx + 4]", "dword ptr [rbx + 8]"], f"client-{steam}")

        def test_a_changed_byte_turns_the_feature_off(self):
            for name in self.doc["features"][FEATURE]["symbols"]:
                if name not in self.doc["symbols"]:  # a call target, checked by a probe in its own body
                    continue
                find = self.doc["symbols"][name]["find"][0]
                pattern = pattern_bytes(find)
                begin = self.symbols[find.get("scope", {}).get("symbol", name)]["rva"]
                hits = [h for h in self.image.find(pattern, limit=256) if begin <= h < begin + UPDATE_BYTES]
                self.assertEqual(len(hits), 1, f"client-{steam}: {name}")
                _, _, feats = Resolver(flip_byte(self.image, hits[0]), self.doc).run()  # every pattern begins with a fixed byte
                self.assertFalse(feats.get(FEATURE), f"client-{steam}: a changed {name}")

        def test_direct_guard_with_and_without_figure_lines(self):
            direct = WANT[steam]["models/ChainWindDirect"]
            self.assertEqual(self.image.img[direct + 6], 0x74)
            for guard in (0x73, 0x75):  # Kiln's jae, then an unrelated jne that skips valid lines
                symbols, _, feats = Resolver(flip_byte(self.image, direct + 6, 0x74 ^ guard), self.doc).run()
                self.assertEqual(feats[FEATURE], guard == 0x73)
                if feats[FEATURE]:
                    self.assertEqual(symbols["models/ChainWindDirect"]["rva"], direct)

    LineWindSigdb.__name__ = LineWindSigdb.__qualname__ = f"LineWindSigdb_{steam}"
    return LineWindSigdb


class OlderClients(unittest.TestCase):
    def test_the_same_offsets(self):
        doc = subdoc(merged(ROOT / "sigdb/symbols/client.json"), (FEATURE,))
        for build in OLDER:
            with self.subTest(client=build):
                symbols, constants, features = Resolver(Image(BIN / f"client-{build}/enshrouded.exe"), doc).run()
                self.assertTrue(features.get(FEATURE), {n: r.get("error") for n, r in symbols.items() if not r.get("ok")})
                self.assertEqual({n: constants[n]["value"] for n in CONSTANTS}, CONSTANTS)


def load_tests(loader, _tests, _pattern):
    suite = unittest.TestSuite(loader.loadTestsFromTestCase(OlderClients))
    for want, (steam, path) in CLIENTS.items():
        sha = hashlib.sha256(path.read_bytes()).hexdigest()  # a client that isn't there is an error, never a pass
        if sha != want:
            raise AssertionError(f"{path}: sha256 {sha}, expected {want}")
        suite.addTests(loader.loadTestsFromTestCase(make_case(steam, path)))
    return suite


if __name__ == "__main__":
    unittest.main()
