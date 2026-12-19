#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Static anchors of the character editor's body lane (docs/re/character-editor-body.md) on every measured exe.

python3 -I native/services/characters/tests/character_body_sigdb_test.py [--exe <enshrouded.exe or enshrouded_server.exe> ...]

sigdb/symbols/client.d/character-body-render.json (client only) and sigdb/symbols/server.d/character-body.json (server
world code, shared with the client) pin:
  - body colours: render_equipment_models_ag2's worker looks up skin, eyebrow and eye colour once per entity, gives all
    three to body slots 0..14 and writes them as instance shader parameters 0..2; hair and beard bind a gradient texture;
    the preview's AppearancePrefix and Update do the same lookups (features body.tints, body.hair_gradient);
  - scale: the collider record takes CurrentTransform.scale.x and the per-step update puts the template element back;
    the client's slot matrices carry RenderTransform's scale and slot attachments multiply in their own ScaleComponent
    (body.collider_scale, body.render_scale);
  - animation: locomotion_animation's helper writes the player graph's two retarget selectors (female, new
    proportions) from CharacterSetup; the client hands the template's entity retarget profile to the graph's creation
    (body.graph_inputs, body.graph_retarget).
Per build and from the executable's own bytes this test proves that every body.* feature resolves with the expected
values, checks the facts again by decoding the code with Capstone (not by the patterns), and flips one byte of each
captured value to show the feature turns off. Requires Capstone. Mutations change an in-memory PE image only; nothing
is launched or written. A build whose exe is not on this machine is skipped.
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
from capstone.x86_const import X86_OP_IMM, X86_OP_MEM  # noqa: E402
from peimg import Image  # noqa: E402
from sides import merged  # noqa: E402
from sigdb_check import Resolver, parse  # noqa: E402

BIN = Path("/mnt/Dongus/kiln-wave/sfi/out/binaries")
CLIENT, SERVER = "client", "server"
BUILDS = {
    "5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77": (CLIENT, 26430625, BIN / "client-26430625/enshrouded.exe"),
    "9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c": (CLIENT, 27054636, BIN / "client-27054636/enshrouded.exe"),
    "20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d": (CLIENT, 27063612, BIN / "client-27063612/enshrouded.exe"),
    "12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33": (CLIENT, 27093864, BIN / "client-27093864/enshrouded.exe"),
    "598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6": (CLIENT, 27234833, BIN / "client-27234833/enshrouded.exe"),
    "189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478": (CLIENT, 27410447, BIN / "client-27410447/enshrouded.exe"),
    "f0d824be7fcd48ebfe2458ff5c28da26060c2074e3ec1fcac587e5a1d508aeb2": (SERVER, 26430253, BIN / "server-26430253/enshrouded_server.exe"),
    "d6037fd60049a7f4a596f8d5015441e27ffa8d607893ed57231d8cb1c08a3605": (SERVER, 27054986, BIN / "server-27054986/enshrouded_server.exe"),
    "3eda8e4e573afc5cea38620d1cc00edfc9944ccab1dc2a9fe8360dfe7c3ed956": (SERVER, 27094742, BIN / "server-27094742/enshrouded_server.exe"),
    "41bef0566eefafc2c40e44d40d3c95249c718958f11a4677980a063e9fa35ea3": (SERVER, 27235125, BIN / "server-27235125/enshrouded_server.exe"),
    "8fbc801bcbe6645cf0a37f8f98a7d9352e475506bb7118640f55e9037814a427": (SERVER, 27410843, BIN / "server-27410843/enshrouded_server.exe"),
}
SHARED = ("body.graph_inputs", "body.collider_scale")
CLIENT_ONLY = ("body.tints", "body.hair_gradient", "body.render_scale", "body.graph_retarget")
FEMALE, NEW_PROPORTIONS = 0xD62F6DD5, 0xCBFE8470
CONSTANTS = {
    "body/setup.hair_color": 0x14, "body/setup.beard_color": 0x18, "body/setup.skin_color": 0x1C,
    "body/setup.eyebrow_color": 0x20, "body/setup.eye_color": 0x24, "body/setup.new_proportions": 0x28,
    "body/preset.skin_color": 0x1BC, "body/preset.eyebrow_color": 0x1C0, "body/preset.eye_color": 0x1C4,
    "body/slot.count": 24, "body/slot.body_last": 14, "body/slot.hair": 1, "body/slot.beard": 3,
    "body/color_map.count": 0x8C, "body/color_map.capacity": 0x48, "body/color_map.bits": 0x40,
    "body/color_map.keys": 0x60, "body/color_map.values": 0x78,
    "body/gradient_map.count": 0x6C, "body/gradient_map.capacity": 0x28, "body/gradient_map.bits": 0x20,
    "body/gradient_map.keys": 0x40, "body/instance.colors": 0x1A4, "body/instance.gradient": 0x1A0,
    "body/render_transform.scale": 0x28, "body/render_transform.scale_z": 0x30, "body/graph_resource.retarget": 0x10,
    "body/graph.input_female": FEMALE, "body/graph.input_new_proportions": NEW_PROPORTIONS,
    "body/graph.bool_inputs": 0xC0, "body/graph.bool_count": 17,
    "body/transform.scale": 0x28, "body/collider.template": 0x68, "body/collider.scale": 0x74,
    # the looks worker's locals and fields (visuals' character-looks taps capture body/GradientLookup and the colour
    # lookups, so subdoc brings their definitions and the constants they capture along)
    "looks/worker.setup": 0x20, "looks/worker.slot_local": 0x30, "looks/worker.gradients": 0x70,
    "looks/worker.skin_local": 0x608, "looks/worker.eyebrow_local": 0x48, "looks/worker.eye_local": 0x4C,
}
# The render system's model-instance pointer moved between 26430625 and 27054636 (the thunks read +0x98, then +0xa0).
RENDER_INSTANCES = {26430625: 0x98}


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
            # a name only a rel32 capture gives (body/ColorPresetLookup, speed/GraphWrap ...): the definitions whose
            # patterns capture it come along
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
    side, steam, _ = BUILDS[sha]
    features = SHARED + (CLIENT_ONLY if side == CLIENT else ())

    class CharacterBodySigdb(unittest.TestCase):
        @classmethod
        def setUpClass(cls):
            cls.image = Image(path)
            cls.doc = subdoc(merged(ROOT / f"sigdb/symbols/{side}.json"), features)
            cls.symbols, cls.constants, cls.features = Resolver(cls.image, cls.doc).run()
            cls.cs = Cs(CS_ARCH_X86, CS_MODE_64)
            cls.cs.detail = True
            cls.cs.skipdata = True

        def rva(self, name):
            r = self.symbols.get(name, {})
            self.assertTrue(r.get("ok"), f"{steam}: {name}: {r}")
            return r["rva"]

        def decode(self, name, size):
            start = self.rva(name)
            return [i for i in self.cs.disasm(self.image.img[start:start + size], start) if i.mnemonic != ".byte"]

        def calls(self, insns, target):
            return [i for i in insns if i.mnemonic == "call" and i.operands and i.operands[0].type == X86_OP_IMM and
                    i.operands[0].imm == target]

        def test_every_feature_resolves_with_the_expected_values(self):
            for f in features:
                self.assertTrue(self.features.get(f), f"{steam}: {f} is off: " + str({
                    n: r for n, r in self.symbols.items() if not r.get("ok")}) + str({
                    n: r for n, r in self.constants.items() if not r.get("ok")}))
            for name in self.doc["constants"]:
                r = self.constants[name]
                want = RENDER_INSTANCES.get(steam, 0xA0) if name == "body/render.instances" else CONSTANTS[name]
                self.assertEqual(r.get("value"), want, f"{steam}: {name}")

        def test_the_graph_selectors_come_from_charactersetup(self):
            # decoded: female = (gender byte == 0) with `test cl, cl; sete r8b`, new proportions = the byte at +0x28
            insns = self.decode("body/GraphGenderInputs", 0xA0)  # the no-override path (gender read) is out of line
            text = [(i.mnemonic, i.op_str) for i in insns]
            imm = [i for i in insns if i.mnemonic == "mov" and i.op_str.startswith("edx, ")]
            self.assertEqual([i.operands[1].imm for i in imm][:2], [FEMALE, NEW_PROPORTIONS], f"{steam}: input order")
            self.assertIn(("movzx", "edi, byte ptr [rax + 0x28]"), text, f"{steam}: useNewProportions read")
            self.assertIn(("movzx", "ecx, byte ptr [rdx]"), text, f"{steam}: the gender byte (CharacterSetup +0)")
            self.assertIn(("sete", "r8b"), text, f"{steam}: female is gender == 0 (keen::Gender Female = 0)")
            self.assertIn(("movzx", "r8d, dil"), text, f"{steam}: new proportions passed as read")
            self.assertEqual(len(self.calls(insns, self.rva("body/GraphSetBool"))), 2, f"{steam}: two bool writes")

        def test_the_collider_record_keeps_the_scale_and_the_template_returns(self):
            for guard, want in (("@body/ColliderCreate.record", ("mov", "qword ptr [r15 + 0x68], rax")),
                                ("@body/ColliderCreate.record", ("movss", "dword ptr [r15 + 0x74], xmm0")),
                                ("@body/ColliderUpdate.template", ("mov", "qword ptr [r14 + 0x68], rax")),
                                ("@body/Collider.scale", ("movss", "xmm6, dword ptr [rcx + 0x28]"))):
                find = self.doc["symbols"][guard]["find"][0]
                at = Resolver(self.image, {}).scan(parse(find["pattern"])[0], self.image.text_va,
                                                   self.image.text_va + len(self.image.text))
                self.assertEqual(len(at), 1, f"{steam}: {guard}")
                insns = list(self.cs.disasm(self.image.img[at[0]:at[0] + parse(find["pattern"])[2]], at[0]))
                self.assertIn(want, [(i.mnemonic, i.op_str) for i in insns], f"{steam}: {guard}")

        def test_client_colours_are_three_lookups_then_three_parameters(self):
            if side != CLIENT:
                self.skipTest("client only")
            lookup = self.rva("body/ColorPresetLookup")
            worker = self.decode("body/EquipmentWorker", 1792)
            sites = self.calls(worker, lookup)
            self.assertEqual(len(sites), 3, f"{steam}: lookups in the worker")
            by_addr = {i.address: k for k, i in enumerate(worker)}
            reads = [worker[by_addr[c.address] - 1].op_str for c in sites]
            self.assertEqual(reads, ["ecx, dword ptr [rcx + 0x1c]", "ecx, dword ptr [rcx + 0x20]",
                                     "ecx, dword ptr [rcx + 0x24]"], f"{steam}: skin, eyebrow, eye in order")
            self.assertEqual(len(self.calls(self.decode("preview/AppearancePrefix", 1712), lookup)), 3,
                             f"{steam}: lookups in the preview")
            params = self.calls(worker, self.rva("body/InstanceColorThunk"))
            self.assertEqual(len(params), 3, f"{steam}: shader parameters 0..2")
            idx = [worker[by_addr[c.address] - 3].op_str for c in params]
            self.assertEqual(idx, ["r8d, r8d", "r8b, 1", "r8b, 2"], f"{steam}: parameter indices")
            store = [i for i in self.decode("body/InstanceSetColor", 0x40) if i.mnemonic == "mov" and
                     i.operands[0].type == X86_OP_MEM]
            self.assertTrue(any(op.operands[0].mem.disp == 0x1A4 and op.operands[0].mem.scale == 4 for op in store),
                            f"{steam}: colour index * 4 + 0x1a4")

        def test_client_hair_and_beard_bind_one_gradient(self):
            if side != CLIENT:
                self.skipTest("client only")
            grad = self.rva("body/GradientLookup")
            self.assertEqual(len(self.calls(self.decode("body/EquipmentWorker", 1792), grad)), 1, f"{steam}: world")
            self.assertEqual(len(self.calls(self.decode("preview/Update", 4815), grad)), 1, f"{steam}: preview")
            store = [i for i in self.decode("body/InstanceSetGradient", 0x38) if i.mnemonic == "mov" and
                     i.operands[0].type == X86_OP_MEM]
            self.assertTrue(any(op.operands[0].mem.disp == 0x1A0 for op in store), f"{steam}: texture at +0x1a0")

        def test_client_slot_matrices_carry_the_scale(self):
            if side != CLIENT:
                self.skipTest("client only")
            text = [(i.mnemonic, i.op_str) for i in self.decode("body/RenderTransformMatrix", 0xC0)]
            self.assertIn(("movsd", "xmm2, qword ptr [rbx + 0x28]"), text, f"{steam}: scale x, y")
            self.assertIn(("mov", "eax, dword ptr [rbx + 0x30]"), text, f"{steam}: scale z")
            self.assertGreaterEqual(sum(1 for m, _ in text if m == "mulss"), 3, f"{steam}: rows multiplied")

        def test_a_changed_byte_turns_its_feature_off(self):
            for guard, capture, feature in (
                ("body/GraphGenderInputs", "body/setup.new_proportions", "body.graph_inputs"),
                ("body/GraphGenderInputs", "body/graph.input_female", "body.graph_inputs"),
                ("@body/ColliderCreate.record", "body/collider.scale", "body.collider_scale"),
                ("@body/ColliderUpdate.template", "body/collider.template", "body.collider_scale"),
                ("@body/EquipmentWorker.colors", "body/setup.eye_color", "body.tints"),
                ("@body/EquipmentWorker.body_slots", "body/slot.body_last", "body.tints"),
                ("@body/AppearancePrefix.colors", "body/preset.skin_color", "body.tints"),
                ("@body/EquipmentWorker.gradient", "body/setup.beard_color", "body.hair_gradient"),
                ("@body/RenderTransformMatrix.scale", "body/render_transform.scale", "body.render_scale"),
                ("@body/ClientGraphUpdate.retarget", "body/graph_resource.retarget", "body.graph_retarget"),
            ):
                if feature not in features:
                    continue
                find = self.doc["symbols"][guard]["find"][0]
                rx, holes, _ = parse(find["pattern"])
                if "scope" in find:
                    lo = self.rva(find["scope"]["symbol"])
                    hi = lo + find["scope"]["size"]
                else:
                    lo, hi = self.image.text_va, self.image.text_va + len(self.image.text)
                hits = Resolver(self.image, {}).scan(rx, lo, hi)
                self.assertEqual(len(hits), 1, f"{steam}: {guard} is not unique")
                at = hits[0] + next(off for name, _, off in holes if name == capture)
                _, _, after = Resolver(changed(self.image, at, bytes([self.image.img[at] ^ 1])), self.doc).run()
                self.assertFalse(after.get(feature), f"{steam}: flipping {capture} in {guard} left {feature} on")

    CharacterBodySigdb.__name__ = f"CharacterBodySigdb_{side}_{steam}"
    CharacterBodySigdb.__qualname__ = CharacterBodySigdb.__name__
    return CharacterBodySigdb


def load(exes):
    suite = unittest.TestSuite()
    given = {hashlib.sha256(Path(e).read_bytes()).hexdigest(): Path(e) for e in exes}
    for sha, (side, steam, default) in BUILDS.items():
        path = given.get(sha) if exes else default
        if path is None or not path.is_file():
            if exes:
                continue
            suite.addTest(unittest.FunctionTestCase(lambda s=side, b=steam, p=default: (_ for _ in ()).throw(
                unittest.SkipTest(f"{s} {b}: {p} is not on this machine"))))
            continue
        suite.addTests(unittest.defaultTestLoader.loadTestsFromTestCase(cases(path, sha)))
    return suite


if __name__ == "__main__":
    ap = argparse.ArgumentParser()
    ap.add_argument("--exe", action="append", default=[], help="a measured exe (default: the eleven under " + str(BIN) + ")")
    args = ap.parse_args()
    result = unittest.TextTestRunner(verbosity=1).run(load(args.exe))
    sys.exit(0 if result.wasSuccessful() else 1)
