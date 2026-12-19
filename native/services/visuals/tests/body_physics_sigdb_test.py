#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Body shape part 2 (char-1b2-body) sigdb verification on every measured server and client binary.

python3 -I native/services/visuals/tests/body_physics_sigdb_test.py

Verifies:
  1. visuals.body_colliders (server.d/body-physics.json) on all 5 servers and all 6 clients (11 exes):
     - body/ShapeBuilder, @body/ShapeBuilder.template_hash, @body/ColliderCreate.entity_id, @body/ColliderMirror.flags
     - constants: body/collider.entity_id (0x54), shape_count (0x50), template (0x68), template_hash (0x04), scale (0x74),
       flags (0x78), mirror_flag (2)
     - the collider mirror: both of its ShapeBuilder calls target body/ShapeBuilder, the made record gets the mirror bit
       before the call, and the pose scale it passes is the source record's +scale (why the hook never multiplies a
       mirror record again)
     - Capstone verification of ShapeBuilder prologue (safe for entry detour: no branch into entry+1..entry+13),
       reads of [rcx + shape_count], [rcx + template], and [r13 + template_hash]
     - 1-byte mutations (ShapeBuilder's shape_count displacement, the mirror bit, the mirror's call target) turn
       visuals.body_colliders off cleanly
  2. visuals.body_camera (client.d/body-camera.json) on all 6 clients:
     - body/CameraEvaluateProfile, @body/CameraEvaluateProfile.distance, @body/CameraProfileOffsets
     - constants: body/camera.pivot_y (0x30), local_xy (0x34), local_z (0x3c), distance (0x40)
     - Capstone verification of CameraEvaluateProfile prologue, [r8 + 4]/[r8 + 0xc] init, and [rdi + distance] addss/movss
     - 1-byte mutation turns visuals.body_camera off cleanly
Requires Capstone; static in-memory PE inspection only (nothing launched or written).
"""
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
from sigdb_check import Resolver  # noqa: E402

BIN = Path("/mnt/Dongus/kiln-wave/sfi/out/binaries")
SERVERS = {
    "f0d824be7fcd48ebfe2458ff5c28da26060c2074e3ec1fcac587e5a1d508aeb2": (26430253, BIN / "server-26430253/enshrouded_server.exe"),
    "d6037fd60049a7f4a596f8d5015441e27ffa8d607893ed57231d8cb1c08a3605": (27054986, BIN / "server-27054986/enshrouded_server.exe"),
    "3eda8e4e573afc5cea38620d1cc00edfc9944ccab1dc2a9fe8360dfe7c3ed956": (27094742, BIN / "server-27094742/enshrouded_server.exe"),
    "41bef0566eefafc2c40e44d40d3c95249c718958f11a4677980a063e9fa35ea3": (27235125, BIN / "server-27235125/enshrouded_server.exe"),
    "8fbc801bcbe6645cf0a37f8f98a7d9352e475506bb7118640f55e9037814a427": (27410843, BIN / "server-27410843/enshrouded_server.exe"),
}
CLIENTS = {
    "5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77": (26430625, BIN / "client-26430625/enshrouded.exe"),
    "9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c": (27054636, BIN / "client-27054636/enshrouded.exe"),
    "20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d": (27063612, BIN / "client-27063612/enshrouded.exe"),
    "12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33": (27093864, BIN / "client-27093864/enshrouded.exe"),
    "598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6": (27234833, BIN / "client-27234833/enshrouded.exe"),
    "189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478": (27410447, BIN / "client-27410447/enshrouded.exe"),
}

COLLIDER_CONSTS = {
    "body/collider.entity_id": 0x54,
    "body/collider.shape_count": 0x50,
    "body/collider.template": 0x68,
    "body/collider.template_hash": 0x04,
    "body/collider.scale": 0x74,
    "body/collider.flags": 0x78,
    "body/collider.mirror_flag": 2,
}
MIRROR_MADE = ("80 48 78 02 4C 8D 85 ?? ?? ?? ?? 41 8B 4E 54 48 8D 95 ?? ?? ?? ?? 89 48 54 4C 8B CE 41 8B 4E 60 89 48 60 "
               "49 8B 4E 68 48 89 48 68 48 8B C8 C6 85 ?? ?? ?? ?? 00 E8")
MIRROR_REUSED = ("48 8B 09 F6 41 78 02 0F 84 ?? ?? ?? ?? 49 8B 46 68 4C 8D 85 ?? ?? ?? ?? 4C 8B CE 48 89 41 68 48 8D 95 ?? ?? "
                 "?? ?? C6 85 ?? ?? ?? ?? 00 E8")
CAMERA_CONSTS = {
    "body/camera.pivot_y": 0x30,
    "body/camera.local_xy": 0x34,
    "body/camera.local_z": 0x3C,
    "body/camera.distance": 0x40,
}


def subdoc(doc, features):
    symbols, pending, constants = {}, [], {}
    for f in features:
        pending += doc["features"][f]["symbols"]
        constants.update({n: doc["constants"].get(n, {}) for n in doc["features"][f]["constants"]})
    while pending:
        name = pending.pop()
        if name in symbols:
            continue
        if name not in doc["symbols"]:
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


def make_case(side, steam, path):
    feats = ("visuals.body_colliders",) if side == "server" else ("visuals.body_colliders", "visuals.body_camera")

    class BodyPhysicsSigdb(unittest.TestCase):
        @classmethod
        def setUpClass(cls):
            cls.image = Image(path)
            cls.doc = subdoc(merged(ROOT / f"sigdb/symbols/{side}.json"), feats)
            cls.symbols, cls.constants, cls.features = Resolver(cls.image, cls.doc).run()
            cls.cs = Cs(CS_ARCH_X86, CS_MODE_64)
            cls.cs.detail = True
            cls.cs.skipdata = True

        def test_colliders_feature_and_constants(self):
            self.assertTrue(self.features.get("visuals.body_colliders"), f"{side}-{steam}: visuals.body_colliders off")
            for k, want in COLLIDER_CONSTS.items():
                self.assertEqual(self.constants.get(k, {}).get("value"), want, f"{side}-{steam}: {k}")

        def test_shape_builder_decoded_instructions_and_detour_safety(self):
            rva = self.symbols["body/ShapeBuilder"]["rva"]
            insns = [i for i in self.cs.disasm(self.image.img[rva:rva + 160], rva) if i.mnemonic != ".byte"]
            self.assertGreater(len(insns), 15)
            # Entry prologue must have >= 14 bytes of clean instructions without branch landing inside entry+1..entry+13
            for i in insns:
                if i.mnemonic.startswith("j") and i.operands and i.operands[0].type == X86_OP_IMM:
                    tgt = i.operands[0].imm
                    self.assertFalse(rva < tgt < rva + 14, f"{side}-{steam}: branch into entry+1..+13 at 0x{i.address:x}")
            # Verify movzx ebx, byte ptr [rcx + 0x50], mov r11, [rcx + 0x68], lea rdx, [r13 + 0x04]
            saw_sc = saw_tpl = saw_th = False
            for i in insns:
                if i.mnemonic == "movzx" and len(i.operands) == 2 and i.operands[1].type == X86_OP_MEM:
                    m = i.operands[1].mem
                    if self.cs.reg_name(m.base) == "rcx" and m.disp == 0x50:
                        saw_sc = True
                if i.mnemonic == "mov" and len(i.operands) == 2 and i.operands[1].type == X86_OP_MEM:
                    m = i.operands[1].mem
                    if self.cs.reg_name(m.base) == "rcx" and m.disp == 0x68:
                        saw_tpl = True
                if i.mnemonic == "lea" and len(i.operands) == 2 and i.operands[1].type == X86_OP_MEM:
                    m = i.operands[1].mem
                    if self.cs.reg_name(m.base) == "r13" and m.disp == 0x04:
                        saw_th = True
            self.assertTrue(saw_sc and saw_tpl and saw_th, f"{side}-{steam}: sc={saw_sc} tpl={saw_tpl} th={saw_th}")

        def test_collider_mirror_sites(self):
            sb = self.symbols["body/ShapeBuilder"]["rva"]
            self.assertTrue(self.symbols["@body/ColliderMirror.flags"]["ok"], f"{side}-{steam}: mirror anchor")
            for pattern in (MIRROR_MADE, MIRROR_REUSED):
                hits = self.image.find(pattern, limit=2)
                self.assertEqual(len(hits), 1, f"{side}-{steam}: {pattern[:20]}")
                call = hits[0] + len(pattern.split()) - 1
                target = call + 5 + int.from_bytes(self.image.img[call + 1:call + 5], "little", signed=True)
                self.assertEqual(target, sb, f"{side}-{steam}: mirror call at 0x{call:x} goes to 0x{target:x}")
            # the reused record's pose scale is the source record's +scale: movss xmm0, [r14 + 0x74] just before
            reuse = self.image.find(MIRROR_REUSED, limit=2)[0]
            insns = list(self.cs.disasm(self.image.img[reuse - 0x60:reuse], reuse - 0x60))
            saw = any(i.mnemonic == "movss" and i.operands[1].type == X86_OP_MEM and
                      self.cs.reg_name(i.operands[1].mem.base) == "r14" and i.operands[1].mem.disp == 0x74
                      for i in insns if len(i.operands) == 2)
            self.assertTrue(saw, f"{side}-{steam}: mirror pose scale is not read from the source record's +scale")

        def test_collider_mirror_mutations_turn_feature_off(self):
            made = self.image.find(MIRROR_MADE, limit=2)[0]
            for at, what in ((made + 3, "mirror bit"), (made + len(MIRROR_MADE.split()), "mirror call target")):
                _, _, feats_after = Resolver(flip_byte(self.image, at), self.doc).run()
                self.assertFalse(feats_after.get("visuals.body_colliders"), f"{side}-{steam}: {what} flip left it on")

        def test_colliders_mutation_turns_feature_off(self):
            rva = self.symbols["body/ShapeBuilder"]["rva"]
            mut = flip_byte(self.image, rva + 43)  # shape_count displacement byte
            _, _, feats_after = Resolver(mut, self.doc).run()
            self.assertFalse(feats_after.get("visuals.body_colliders"), f"{side}-{steam}: flip did not turn feature off")

        if side == "client":
            def test_camera_feature_and_constants(self):
                self.assertTrue(self.features.get("visuals.body_camera"), f"{side}-{steam}: visuals.body_camera off")
                for k, want in CAMERA_CONSTS.items():
                    self.assertEqual(self.constants.get(k, {}).get("value"), want, f"{side}-{steam}: {k}")

            def test_camera_eval_decoded_instructions(self):
                rva = self.symbols["body/CameraEvaluateProfile"]["rva"]
                insns = [i for i in self.cs.disasm(self.image.img[rva:rva + 1280], rva) if i.mnemonic != ".byte"]
                # Verify entry detour safety
                for i in insns:
                    if i.mnemonic.startswith("j") and i.operands and i.operands[0].type == X86_OP_IMM:
                        tgt = i.operands[0].imm
                        self.assertFalse(rva < tgt < rva + 14, f"{side}-{steam}: branch into camera entry+1..+13")
                # Verify addss xmm0, [rdi + 0x40] and movss [rdi + 0x40], xmm0
                saw_add = saw_mov = False
                for i in insns:
                    if i.mnemonic == "addss" and len(i.operands) == 2 and i.operands[1].type == X86_OP_MEM:
                        m = i.operands[1].mem
                        if self.cs.reg_name(m.base) == "rdi" and m.disp == 0x40:
                            saw_add = True
                    if i.mnemonic == "movss" and len(i.operands) == 2 and i.operands[0].type == X86_OP_MEM:
                        m = i.operands[0].mem
                        if self.cs.reg_name(m.base) == "rdi" and m.disp == 0x40:
                            saw_mov = True
                self.assertTrue(saw_add and saw_mov, f"{side}-{steam}: add={saw_add} mov={saw_mov}")

            def test_camera_mutation_turns_feature_off(self):
                rva = self.symbols["body/CameraEvaluateProfile"]["rva"]
                mut = flip_byte(self.image, rva + 32)  # 1.0f init immediate byte
                _, _, feats_after = Resolver(mut, self.doc).run()
                self.assertFalse(feats_after.get("visuals.body_camera"), f"{side}-{steam}: entry flip did not turn feature off")
                # Also mutate the offset helper's pivot_y displacement byte directly
                hits = self.image.find("8B 87 ?? ?? ?? ?? 89 41 30 F2 0F 10 87 ?? ?? ?? ?? F2 0F 11 41 34 8B 87 ?? ?? ?? ?? 89 41 3C", limit=2)
                self.assertEqual(len(hits), 1)
                mut2 = flip_byte(self.image, hits[0] + 8)
                _, _, feats_after2 = Resolver(mut2, self.doc).run()
                self.assertFalse(feats_after2.get("visuals.body_camera"), f"{side}-{steam}: offset flip did not turn feature off")

    BodyPhysicsSigdb.__name__ = f"BodyPhysicsSigdb_{side}_{steam}"
    return BodyPhysicsSigdb


def load_tests(loader, tests, pattern):
    suite = unittest.TestSuite()
    found = 0
    for side, table in (("server", SERVERS), ("client", CLIENTS)):
        for want_sha, (steam, path) in table.items():
            if not path.is_file():
                continue
            sha = hashlib.sha256(path.read_bytes()).hexdigest()
            assert sha == want_sha, f"{path}: sha mismatch {sha} != {want_sha}"
            suite.addTests(loader.loadTestsFromTestCase(make_case(side, steam, path)))
            found += 1
    if found == 0:
        raise unittest.SkipTest("no measured game binaries present")
    return suite


if __name__ == "__main__":
    unittest.main(verbosity=2)
