#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Parts in mods' places (visuals.body_places) on every measured client binary.

python3 -I native/services/visuals/tests/body_places_sigdb_test.py [--print]

Checks, per client:
  - the features visuals.body_places and visuals.body_places_blend resolve, to the expected functions
  - those functions are the ones the equipment worker itself calls (through its thunks, with the renderer at
    body/render.instances), create and remove included
  - a changed byte at any of the new call sites turns its feature off
and, from the client's program catalog and reflection, that render_equipment_models_ag2 still has the lists and the
components the stage reads, with the layouts body_places.cpp asks kiln.types for.
Static, in-memory PE inspection only (nothing launched or written). Needs Capstone.
"""
import copy
import hashlib
import json
import os
import sys
import unittest
from pathlib import Path

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools" / "sigport"))
from capstone import CS_ARCH_X86, CS_MODE_64, Cs  # noqa: E402
from capstone.x86_const import X86_OP_IMM  # noqa: E402
from peimg import Image  # noqa: E402
from sides import merged  # noqa: E402
from sigdb_check import Resolver  # noqa: E402

FEATURES = ("visuals.body_places", "visuals.body_places_blend")
DEFAULT_BINS = [
    Path(os.environ["KILN_GAME_EXES"]) if "KILN_GAME_EXES" in os.environ else None,
    Path("/mnt/Dongus/kiln-wave/sfi/out/binaries"),
    Path.home() / "kiln-runner/game-exes/sfi-binaries",
]
CLIENTS = {
    "5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77": 26430625,
    "9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c": 27054636,
    "20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d": 27063612,
    "12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33": 27093864,
    "598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6": 27234833,
    "189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478": 27410447,
}
# what the worker calls, each through a thunk (create's and remove's are pinned by visual-attachments.json's own patterns)
CALLS = (
    "visuals/CreateInstance", "visuals/RemoveInstances", "body/InstanceBindPose", "body/InstanceSetTransforms",
    "body/InstanceTeleport", "body/InstanceSetColor", "body/InstanceSetGradient", "body/InstanceSetBlendShapes",
    "body/InstanceSetVisibility",
)
ANCHORS = (
    ("@body/EquipmentWorker.bind", "visuals.body_places"),
    ("@body/EquipmentWorker.transform", "visuals.body_places"),
    ("@body/EquipmentWorker.visible", "visuals.body_places"),
    ("@body/EquipmentWorker.blend", "visuals.body_places_blend"),
)
# render_equipment_models_ag2's lists the stage reads (body_places.cpp wrap)
LISTS = {
    "write": {"RenderEquipment"},
    "read": {"RenderTransform", "RenderTeleportCount", "CharacterSetup"},
    "sys_write": {"RenderScene"},
    "sys_read": {"ColorGradientRegistry", "ItemRegistry"},
}
# component fields and their sizes as body_places.cpp asks for them (resolve_layout)
FIELDS = {
    "keen::ecs::RenderEquipment": {"modelHandles": 96, "lastModels": 384, "colors": 288, "hideMask": 4, "uiHideMask": 4,
                                   "blendShapeMask": 4, "renderPoseHandle": 4},
    "keen::ecs::RenderTransform": {"transform": 56},
    "keen::ecs::RenderTeleportCount": {"wasTeleported": 1},
    "keen::ecs::CharacterSetup": {"hairColorId": 4, "beardColorId": 4},
    "keen::ecs::ClientPlayerInputData": {"mask": 2},
}


def find_bin_dir():
    for d in DEFAULT_BINS:
        if d and (d / "client-27410447").is_dir():
            return d
    return DEFAULT_BINS[-1]


def subdoc(doc):
    symbols, pending, constants = {}, [], {}
    for f in FEATURES:
        pending += doc["features"][f]["symbols"]
        constants.update({n: doc["constants"].get(n, {}) for n in doc["features"][f]["constants"]})
    pending += list(CALLS) + ["visuals/AcquireModelFill", "visuals/ReleaseModelMesh"]
    while pending:
        name = pending.pop()
        if name in symbols or name not in doc["symbols"]:
            continue
        symbols[name] = doc["symbols"][name]
        pending += [f["scope"]["symbol"] for f in doc["symbols"][name]["find"] if "scope" in f]
    # a thunk has no find of its own: the anchors that capture it come with the features above
    return {"symbols": symbols, "constants": constants, "features": {f: doc["features"][f] for f in FEATURES}}


def flip_byte(image, rva):
    raw = bytearray(image.img)
    raw[rva] ^= 0xFF
    out = copy.copy(image)
    out.img = bytes(raw)
    tva, vsz = out.sections[".text"]
    out.text = out.img[tva:tva + vsz]
    return out


def worker_calls(image, worker, renderer):
    """The functions the worker calls through `mov rcx, [rcx + renderer]; jmp f` thunks."""
    cs = Cs(CS_ARCH_X86, CS_MODE_64)
    cs.detail = True
    found = set()
    for i in cs.disasm(image.img[worker:worker + 1900], worker):
        if i.mnemonic == "ret":
            break
        if i.mnemonic != "call" or i.operands[0].type != X86_OP_IMM:
            continue
        t = i.operands[0].imm
        head = image.img[t:t + 12]
        if head[:3] == b"\x48\x8b\x89" and int.from_bytes(head[3:7], "little") == renderer and head[7] == 0xE9:
            found.add(t + 12 + int.from_bytes(head[8:12], "little", signed=True))
    return found


def make_case(steam, path):
    class BodyPlacesSigdb(unittest.TestCase):
        @classmethod
        def setUpClass(cls):
            cls.image = Image(path)
            cls.doc = subdoc(merged(ROOT / "sigdb/symbols/client.json"))
            cls.symbols, cls.constants, cls.features = Resolver(cls.image, cls.doc).run()

        def rva(self, name):
            r = self.symbols.get(name, {})
            self.assertTrue(r.get("ok"), f"client-{steam}: {name} unresolved: {r.get('error')}")
            return r["rva"]

        def on(self):
            for f in FEATURES:
                self.assertTrue(self.features.get(f), f"client-{steam}: {f} off")
            return self.constants["body/render.instances"]["value"]

        def test_features_resolve(self):
            self.on()

        def test_qualification_matches_measured_constants(self):
            self.on()
            sha = hashlib.sha256(Path(path).read_bytes()).hexdigest()
            for f in FEATURES:
                qual = self.doc["features"][f].get("qualification")
                self.assertIsInstance(qual, dict, f"client-{steam}: {f} missing qualification")
                self.assertEqual(qual.get("side"), "client")
                entry = next((b for b in qual.get("builds", []) if b.get("exe_sha256") == sha), None)
                self.assertIsNotNone(entry, f"client-{steam}: {f} qualification missing {sha[:12]}")
                self.assertEqual(entry.get("steam_build"), steam)
                for cname, want in entry.get("constants", {}).items():
                    self.assertEqual(self.constants[cname]["value"], want, f"client-{steam}: {f} {cname}")

        def test_the_worker_calls_these(self):
            calls = worker_calls(self.image, self.rva("body/EquipmentWorker"), self.on())
            for name in CALLS:
                self.assertIn(self.rva(name), calls, f"client-{steam}: the worker does not call {name}")

        def test_instance_blend_list(self):
            # the list body_regions.cpp reads: a count byte behind 4 entries of 20 bytes, of an instance a leaf finds
            self.on()
            entries = self.constants["body/instance.blend_entries"]["value"]
            self.assertEqual(self.constants["body/instance.blend_count"]["value"], entries + 4 * 20, f"client-{steam}")
            lookup = self.rva("body/InstanceLookup")
            code = self.image.img[lookup:lookup + 48]
            self.assertEqual(code[:3], b"\x85\xd2\x74", f"client-{steam}: the lookup does not start with its handle test")
            self.assertIn(b"\x41\x81\xe0\xff\xff\xff\x00", code, f"client-{steam}: no 24-bit index in the lookup")
            self.assertNotIn(b"\xe8", code[:code.index(b"\xc3")], f"client-{steam}: the lookup calls something")

        def test_a_changed_instance_list_turns_the_feature_off(self):
            self.on()
            setter = self.rva("body/InstanceSetBlendShapes")
            from sigdb_check import parse
            rx, _, _ = parse(self.doc["symbols"]["@body/InstanceSetBlendShapes"]["find"][0]["pattern"])
            hits = Resolver(self.image, self.doc).scan(rx, setter, setter + 128)
            self.assertEqual(len(hits), 1, f"client-{steam}: the setter's anchor hit count")
            _, _, features = Resolver(flip_byte(self.image, hits[0]), self.doc).run()
            self.assertFalse(features.get("visuals.body_places_blend"), f"client-{steam}: changed, still on")

        def test_changed_call_sites_turn_the_feature_off(self):
            self.on()
            worker = self.rva("body/EquipmentWorker")
            resolver = Resolver(self.image, self.doc)
            from sigdb_check import parse
            for anchor, feature in ANCHORS:
                rx, _, _ = parse(self.doc["symbols"][anchor]["find"][0]["pattern"])
                hits = resolver.scan(rx, worker, worker + 1792)
                self.assertEqual(len(hits), 1, f"client-{steam}: {anchor} hit count")
                _, _, features = Resolver(flip_byte(self.image, hits[0]), self.doc).run()
                self.assertFalse(features.get(feature), f"client-{steam}: {anchor} changed, {feature} still on")

    BodyPlacesSigdb.__name__ = f"BodyPlacesSigdb_client_{steam}"
    return BodyPlacesSigdb


class BodyPlacesCatalog(unittest.TestCase):
    """What the stage reads by name, in each client's program catalog and reflection."""

    def test_program_lists(self):
        seen = 0
        for sha, steam in CLIENTS.items():
            path = ROOT / f"sigdb/programs/client/{sha}.json"
            if not path.is_file():
                continue
            programs = {p["name"]: p for p in json.loads(path.read_text())["programs"]}
            lists = programs["render_equipment_models_ag2"]["lists"]
            for kind, names in LISTS.items():
                have = {n.rsplit("::", 1)[-1] for n in lists.get(kind, [])}
                self.assertFalse(names - have, f"client-{steam}: {kind} lacks {names - have}")
            seen += 1
        self.assertGreater(seen, 0)

    def test_component_fields(self):
        seen = 0
        for sha, steam in CLIENTS.items():
            path = ROOT / f"sigdb/types/client/{sha}.json"
            if not path.is_file():
                continue
            types = {t.get("qualifiedName"): t for t in json.loads(path.read_text())["types"]}
            for name, fields in FIELDS.items():
                have = {f["name"]: f for f in types[name]["fields"]}
                for field, size in fields.items():
                    self.assertIn(field, have, f"client-{steam}: {name}.{field}")
                    # exactly: resolve_layout turns the parts off for any other size
                    self.assertEqual(types[have[field]["type"]]["size"], size, f"client-{steam}: {name}.{field}")
            flags = {v["name"]: v["value"] for v in types["keen::ecs::ClientPlayerFlags"]["values"]}
            self.assertIn("IsInFirstPerson", flags, f"client-{steam}")
            seen += 1
        self.assertGreater(seen, 0)

    def test_rendermodel_renderdata_reflection(self):
        # body_regions.cpp resolves RenderModel.renderData (32-byte ResourceContentReference) + .hash (16-byte ContentHash)
        path = ROOT / "tools/modelcook/tests/fixtures/types-rendermodel.json"
        types = {t["name"]: t for t in json.loads(path.read_text())["types"]}
        rm_fields = {f["name"]: f for f in types["keen::RenderModel"]["fields"]}
        self.assertEqual(rm_fields["renderData"]["type"], "keen::ResourceContentReference")
        self.assertEqual(types["keen::ResourceContentReference"]["size"], 32)
        rcr_fields = {f["name"]: f for f in types["keen::ResourceContentReference"]["fields"]}
        self.assertEqual(rcr_fields["hash"]["offset"], 0)
        self.assertEqual(rcr_fields["hash"]["type"], "keen::ContentHash")
        self.assertEqual(types["keen::ContentHash"]["size"], 16)


def load_tests(loader, tests, pattern):
    bin_dir = find_bin_dir()
    suite = unittest.TestSuite()
    suite.addTests(loader.loadTestsFromTestCase(BodyPlacesCatalog))
    found = 0
    for want_sha, steam in CLIENTS.items():
        path = bin_dir / f"client-{steam}/enshrouded.exe"
        if not path.is_file():
            continue
        sha = hashlib.sha256(path.read_bytes()).hexdigest()
        assert sha == want_sha, f"{path}: sha mismatch {sha} != {want_sha}"
        suite.addTests(loader.loadTestsFromTestCase(make_case(steam, path)))
        found += 1
    assert found, f"no measured game binaries under {bin_dir}"
    return suite


if __name__ == "__main__":
    unittest.main(verbosity=2)
