# SPDX-License-Identifier: MIT
"""Materials in model steps: a MaterialBlock by name, and a glTF's own materials made into blocks. Against a synthetic game (tools/kfc's test builder), with nothing from the real one.

    python3 -m unittest discover -s tools/modelcook/tests -p 'test_material*' -v

With kiln-vfxcook built ($KILN_OUT/vfxcook/bin) the blocks made here also go through the builder, and the flags a model is cooked with are held to the flags the builder writes.
"""
import base64
import json
import math
import os
import struct
import subprocess
import sys
import tempfile
import unittest
import uuid
import zlib
from pathlib import Path
from unittest import mock

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[2]
sys.path[:0] = [str(HERE.parent), str(HERE.parent / "samples"), str(REPO / "tools" / "kfc"), str(REPO / "tools" / "kfc" / "tests")]

import material_sword  # noqa: E402
import rigged_figure  # noqa: E402
from cook import gltf, material as MB, recipe, rendermodel as RM, skin as SK, steps  # noqa: E402
from kfc.archive import Kfc  # noqa: E402
from kfc.blob import Decoder  # noqa: E402
from kfc.blobwrite import Encoder  # noqa: E402
from kfc.refl import TypeDb  # noqa: E402
from test_kfc import build_kfc  # noqa: E402

TYPES = TypeDb.load(HERE / "fixtures" / "types-rendermodel.json")
GAME_MATERIAL = "11111111-0000-4000-8000-000000000001"
NS = uuid.UUID("6f6d2a44-53c1-5c52-9d51-0a3c6e1f2b77")
MANIFEST = json.dumps({"id": "mat-mod", "version": "1.0.0", "side": "both", "clients": "mod"})


def png_bytes(w=8, h=8):
    def chunk(t, d):
        return struct.pack(">I", len(d)) + t + d + struct.pack(">I", zlib.crc32(t + d))
    rows = (b"\0" + b"\xff\x80\x40\xff" * w) * h
    return b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, 6, 0, 0, 0)) + chunk(b"IDAT", zlib.compress(rows)) + chunk(b"IEND", b"")


def block_guid(name, mod="mat-mod"):
    return str(uuid.uuid5(NS, f"{mod}:material:{name}"))


class Base(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.TemporaryDirectory()
        root = Path(cls.tmp.name)
        game = root / "game"
        game.mkdir()
        material = Encoder(TYPES).encode("keen::RenderMaterialResource", {"effectId": "Pbr", "flags": [], "debugName": "m"})
        th = TYPES.get("keen::RenderMaterialResource")["hash"]
        build_kfc(game, [(GAME_MATERIAL, th, 0, material)], [b"unused"], chunk_size=4096)
        k = Kfc(game)
        kb = bytearray((game / "test.kfc").read_bytes())
        vo = struct.unpack_from("<I", kb, 0x80)[0] + 0x80
        for i, (h, _) in enumerate(sorted(k.bundles.items())):
            struct.pack_into("<I", kb, vo + 12 * i, TYPES.get(h)["layout"])
        (game / "test.kfc").write_bytes(bytes(kb))
        cls.kfc = Kfc(game)

    @classmethod
    def tearDownClass(cls):
        cls.kfc.close()
        cls.tmp.cleanup()

    def mod(self, name, steps_, blocks=None, block_text=None):
        root = Path(self.tmp.name) / name
        (root / "assets" / "src").mkdir(parents=True)
        (root / "kiln.mod.json").write_text(MANIFEST)
        material_sword.write(root)
        if blocks is not None or block_text is not None:
            (root / "blocks").mkdir()
            (root / "blocks" / "m.json").write_text(block_text if block_text is not None else json.dumps({"format": 1, "materials": blocks}))
        p = root / "assets" / "cook.json"
        p.write_text(json.dumps({"format": 1, "tool": "modelcook", "out": "cooked", "inputs": {"mat": {"guid": GAME_MATERIAL, "type": "keen::RenderMaterialResource"}}, "steps": steps_}))
        return p

    def model_of(self, p, stem):
        return Decoder(TYPES).decode("keen::RenderModel", (p.parent / "cooked" / f"{stem}.bin").read_bytes())

    def run_recipe(self, p):
        r = recipe.run(p, self.kfc, TYPES, update_manifest=True)
        self.assertTrue(r["ok"], json.dumps(r["steps"], indent=1)[:2000])
        return r


class ByName(Base):
    STEP = {"op": "model", "gltf": "src/frost_sword.gltf", "guid": "44444444-0000-4000-8000-000000000004", "mode": "new", "stem": "s"}

    def test_a_block_by_name_gives_the_model_its_guid_and_flags(self):
        p = self.mod("a", [dict(self.STEP, materialMap={"blade": "steel", "grip": "@mat"})], {"steel": {"kind": "foliage", "shadows": False}})
        self.run_recipe(p)
        d = self.model_of(p, "s")
        got = {m["material"]: m for m in d["materials"]}
        self.assertEqual(set(got), {block_guid("steel"), GAME_MATERIAL})
        self.assertEqual(got[block_guid("steel")]["renderEffectId"], "Pbr")
        self.assertEqual(set(got[block_guid("steel")]["materialFlags"]), {"AlphaTested", "DoubleSided", "DisableShadows", "Translucent", "Foliage"})

    def test_one_material_for_every_primitive(self):
        p = self.mod("b", [dict(self.STEP, material="steel")], {"steel": {}})
        self.run_recipe(p)
        self.assertEqual({m["material"] for m in self.model_of(p, "s")["materials"]}, {block_guid("steel")})

    def test_was_keeps_the_guid(self):
        p = self.mod("c", [dict(self.STEP, material="new_name")], {"new_name": {"was": "old_name"}})
        self.run_recipe(p)
        self.assertEqual(self.model_of(p, "s")["materials"][0]["material"], block_guid("old_name"))

    def test_a_replacement_draws_under_the_game_materials_id(self):
        # Boot serves it under that id and no other. An id of the mod's own would leave the part undrawn.
        for grid in (False, True):
            for block in ({"kind": "cutout"}, {}):
                with self.subTest(grid=grid, block=block):
                    blocks = {"steel": dict(block, replaces=GAME_MATERIAL.upper()), "grip": {}} | ({"veil": Transparent.VEIL} if grid else {})
                    p = self.mod(f"replace-{grid}-{len(block)}", [dict(self.STEP, material="grip", materialMap={"blade": "steel"})], blocks)
                    self.run_recipe(p)
                    got = {m["material"]: (m["renderEffectId"], sorted(m["materialFlags"])) for m in self.model_of(p, "s")["materials"]}
                    self.assertEqual(got, {GAME_MATERIAL: ("Pbr", ["AlphaTested", "Foliage"] if block else ["Foliage"]), block_guid("grip"): ("Pbr", ["Foliage"])})
                    self.assertFalse(recipe.needs_cook(p))

    def test_comments_and_trailing_commas_in_blocks(self):
        p = self.mod("d", [dict(self.STEP, material="steel")], block_text='{ "format": 1, // a block\n "materials": { "steel": { "kind": "cloth", }, }, /* done */ }')
        self.run_recipe(p)
        self.assertIn("DoubleSided", self.model_of(p, "s")["materials"][0]["materialFlags"])

    def test_a_name_that_is_nothing(self):
        p = self.mod("e", [dict(self.STEP, material="nope")], {"steel": {}})
        with self.assertRaisesRegex(steps.StepError, "'nope' is neither a GUID nor a block"):
            recipe.run(p, self.kfc, TYPES)

    def test_a_value_of_the_wrong_type_is_named(self):
        for i, wrong in enumerate(({"translucent": "0.5"}, {"kind": ["cloth"]})):
            with self.subTest(wrong=wrong):
                p = self.mod(f"type-{i}", [dict(self.STEP, material="steel")], {"steel": wrong, "grip": {}})
                with self.assertRaisesRegex(steps.StepError, "material 'steel' in .*\"translucent\" a number"):
                    recipe.run(p, self.kfc, TYPES)
                p = self.mod(f"type-{i}-unused", [dict(self.STEP, material="grip")], {"steel": wrong, "grip": {}})
                self.run_recipe(p)

    def test_a_change_in_the_blocks_means_a_new_cook(self):
        p = self.mod("f", [dict(self.STEP, material="steel")], {"steel": {}})
        self.assertTrue(recipe.needs_cook(p))
        self.run_recipe(p)
        self.assertFalse(recipe.needs_cook(p))
        (p.parent.parent / "blocks" / "m.json").write_text(json.dumps({"format": 1, "materials": {"steel": {"kind": "cutout"}}}))
        self.assertTrue(recipe.needs_cook(p))

    def test_a_cook_made_on_windows_is_known_elsewhere(self):
        # a Windows cook before 0.2.0-dev.33.30 named its sources "..\\blocks\\m.json": a mod shipped with its cooked files was cooked again on Linux
        p = self.mod("windows", [dict(self.STEP, material="steel")], {"steel": {}})
        self.run_recipe(p)
        file = next((p.parent.parent / "assets/cooked").rglob("cook-report.json"))
        report = json.loads(file.read_text())
        blocks = next((p.parent.parent / "blocks").glob("*.json"))
        self.assertIn("../blocks/" + blocks.name, report["sources"])
        report["sources"] = {f.replace("/", "\\"): h for f, h in report["sources"].items()}
        file.write_text(json.dumps(report))
        self.assertFalse(recipe.needs_cook(p))
        blocks.write_text(blocks.read_text() + "\n")
        self.assertTrue(recipe.needs_cook(p))

    def test_a_recipe_written_with_backslashes_is_up_to_date_after_its_cook(self):
        """On Windows a recipe may say "src\\a.gltf", and the steps of the models the blocks place do. The report names the files with "/": the same
        files, not new ones, there and where a mod shipped with its cooked files runs."""
        p = self.mod("backslashes", [dict(self.STEP, materials="gltf", materialMap={"blade": "steel"})], {"steel": {}})
        doc = json.loads(p.read_text())
        doc["steps"][0].pop("stem")
        p.write_text(json.dumps(doc))
        self.run_recipe(p)
        self.assertTrue((p.parent.parent / "blocks/frost_sword.materials.json").is_file())
        self.assertFalse(recipe.needs_cook(p))
        doc["steps"][0]["gltf"] = doc["steps"][0]["gltf"].replace("/", "\\")
        p.write_text(json.dumps(doc))
        file = next((p.parent.parent / "assets/cooked").rglob("cook-report.json"))
        report = json.loads(file.read_text())
        self.assertIn("src/frost_sword.gltf", report["sources"])
        file.write_text(json.dumps(dict(report, recipe_sha256=steps.sha256(p.read_bytes()))))
        self.assertEqual(recipe.sources_of(recipe.load(p), p), sorted([*report["sources"], "../blocks/frost_sword.materials.json"]))
        self.assertFalse(recipe.needs_cook(p))

    def test_a_game_material_still_works_and_reads_no_blocks(self):
        p = self.mod("g", [dict(self.STEP, material="@mat")])
        self.run_recipe(p)
        self.assertEqual(self.model_of(p, "s")["materials"][0]["material"], GAME_MATERIAL)


# keen::RenderMeshDrawData2.pipelineBits as the client computes it from a model's material (client 27410447, upload_model_info 0xe2810, 0xe2d0d..0xe2d3f;
# docs/re/shaders.md 2) and the six-bit batch Culling2_Instanced picks per pass type from the lookup the renderer builds (0xaee60): the entries read
# statically for the effects a cook writes. Pass types: 0 depth, 1 G-buffer, 2 shadow, 3 debug, 4 transparent. This is the static reading the cook
# is held to, not a draw: that a Grid model reaches raster pipeline 131 in a running game is a client check not made here.
FLAG_BIT = {"Tessellated": 0, "AlphaTested": 1, "DoubleSided": 2, "DisableShadows": 3, "CanDissolve": 4, "Translucent": 5, "Foliage": 6, "HashedAlpha": 7}
EFFECT = {"Pbr": 1, "Grid": 6, "Transparent": 8}
LUT = {1: 1 | 1 << 6 | 1 << 12, 6: 1 << 24, 8: 0}


def pipeline_bits(entry):
    flags = sum(1 << FLAG_BIT[f] for f in entry["materialFlags"])
    return EFFECT[entry["renderEffectId"]] | ((((flags & 0x0E) << 3) | (flags & 0x80)) << 4)


def batches(bits):
    """{pass type: batch} for the lookup entries read statically; None when the lookup at these bits was not read."""
    if bits not in LUT:
        return None
    return {t: (LUT[bits] >> (6 * t)) & 63 for t in range(5) if (LUT[bits] >> (6 * t)) & 63}


class Transparent(Base):
    STEP = ByName.STEP
    VEIL = {"kind": "transparent", "shader": "shaders/veil.spv", "tint": "#6090ff"}

    def cooked(self, name, steps_, blocks):
        p = self.mod(name, steps_, blocks)
        r = self.run_recipe(p)
        d = self.model_of(p, "s")
        blob = (p.parent / "cooked" / "s.blob").read_bytes()
        return p, r, d, blob

    def test_a_transparent_block_pairs_effect_grid_with_p8_half_meshes(self):
        _, r, d, blob = self.cooked("a", [dict(self.STEP, materialMap={"blade": "veil", "grip": "steel"})], {"veil": self.VEIL, "steel": {"kind": "metal"}})
        got = {m["material"]: m for m in d["materials"]}
        self.assertEqual(got[block_guid("veil")]["renderEffectId"], "Grid")
        self.assertEqual(got[block_guid("veil")]["materialFlags"], [])
        self.assertEqual(got[block_guid("steel")]["renderEffectId"], "Pbr")
        index = {m["material"]: i for i, m in enumerate(d["materials"])}
        for ms in d["meshes"]:
            fmt = (ms["vertexFormat"], ms["vertexStride"], ms["positionQuantization"])
            self.assertEqual(fmt, ("P", 8, "none") if ms["materialIndex"] == index[block_guid("veil")] else ("PNTCT", 24, "x21y21z21_unorm"))
            if fmt[0] == "P":
                at = d["vertexData"]["start"] + ms["vertexDataByteOffset"]
                self.assertEqual(at % 8, 0)
                for v in range(ms["vertexCount"]):
                    x, y, z, w = struct.unpack_from("<4e", blob, at + 8 * v)
                    self.assertEqual(w, 1.0)
        checks = r["steps"][0]["checks"]
        for c in ("grid_material_meshes_are_p8_half", "half_positions_finite", "half_positions_w_is_one", "half_groups_aligned_8", "half_positions_match_f16",
                  "positions_within_quantization", "normals_match", "indices_valid", "reencodes_byte_exact"):
            self.assertTrue(checks[c], c)

    def test_the_pair_routes_to_the_transparent_pass_only(self):
        entry = MB.entry("veil", {"veil": (self.VEIL, "blocks/m.json")}, "mat-mod")
        self.assertEqual(pipeline_bits(entry), 6)
        self.assertEqual(batches(pipeline_bits(entry)), {4: 1})
        # any flag would move it to lookup entries no static reading covers: the cook writes none
        self.assertIsNone(batches(pipeline_bits(dict(entry, materialFlags=["DoubleSided"]))))
        # the effect named Transparent has no material pool and no batch: it is not what a transparent block draws with
        self.assertEqual(batches(EFFECT["Transparent"]), {})
        plain = MB.entry("steel", {"steel": ({}, "blocks/m.json")}, "mat-mod")
        self.assertEqual(batches(pipeline_bits(plain)), {0: 1, 1: 1, 2: 1})

    def test_every_lod_of_a_mixed_model(self):
        step = dict(self.STEP, materialMap={"blade": "veil", "grip": "steel"}, lods=["src/frost_sword.gltf", "src/frost_sword.gltf"], pixelSizes=[0, 0.02, 0.05])
        _, r, d, blob = self.cooked("b", [step], {"veil": self.VEIL, "steel": {}})
        self.assertEqual(len(d["lods"]), 3)
        veil = next(i for i, m in enumerate(d["materials"]) if m["material"] == block_guid("veil"))
        for lod in d["lods"]:
            meshes = d["meshes"][lod["meshOffset"]:lod["meshOffset"] + lod["meshCount"]]
            self.assertEqual(sorted(m["vertexFormat"] for m in meshes), ["P", "PNTCT"])
            for ms in meshes:
                idx = struct.unpack_from(f"<{ms['indexCount']}H", blob, d["indexData"]["start"] + 2 * ms["indexOffset"])
                self.assertLess(max(idx), ms["vertexCount"])
                self.assertEqual(ms["vertexFormat"] == "P", ms["materialIndex"] == veil)
        self.assertTrue(all(r["steps"][0]["checks"].values()), r["steps"][0]["checks"])

    def test_looks_of_one_mesh_with_other_transparent_parts_have_their_own_vertices(self):
        """The looks of one mesh are built once (cook/reuse.py), but a transparent part's vertices have another format: as cooked alone, also by helpers."""
        blocks = {"veil": self.VEIL, "pane": dict(self.VEIL, tint="#ff0000"), "steel": {"kind": "metal"}, "brass": {}}
        parts = [("steel", "brass"), ("veil", "steel"), ("steel", "veil"), ("pane", "brass"), ("veil", "pane"), ("brass", "steel"), ("steel", "pane")]
        looks = [dict(self.STEP, guid=f"44444444-0000-4000-8000-{i:012x}", stem=f"l{i}", materialMap={"blade": a, "grip": b}) for i, (a, b) in enumerate(parts, 16)]

        def made(name, steps_, jobs):
            p = self.mod(name, steps_, blocks)
            with mock.patch.object(steps.RM, "build", wraps=steps.RM.build) as build:
                r = recipe.run(p, self.kfc, TYPES, update_manifest=True, jobs=jobs)
            self.assertTrue(r["ok"], json.dumps(r["steps"], indent=1)[:2000])
            return {f.name: f.read_bytes() for f in (p.parent / "cooked").glob("*.b*")}, [{k: v for k, v in s.items() if k not in ("step", "sharedBlob")} for s in r["steps"]], build

        together, said, build = made("looks", looks, 1)
        self.assertEqual(build.call_count, 4)  # neither part transparent, the blade, the grip, both
        self.assertEqual(sorted(f for f in together if f.endswith(".blob")), ["l16.blob", "l17.blob", "l18.blob", "l20.blob"])
        files, others, build = made("looks-helpers", looks, 3)
        self.assertEqual((files, others, build.call_count), (together, said, 0))
        for i, look in enumerate(looks):
            files, alone, _ = made(f"looks-{i}", [look], 1)
            self.assertEqual(alone, [said[i]])
            blob = next(s for s in said if s["content_hash"] == said[i]["content_hash"])["blob"].rpartition("/")[2]
            self.assertEqual(files, {f"{look['stem']}.bin": together[f"{look['stem']}.bin"], f"{look['stem']}.blob": together[blob]})

    def test_a_model_of_only_transparent_surfaces(self):
        _, r, d, _ = self.cooked("c", [dict(self.STEP, material="veil")], {"veil": self.VEIL})
        self.assertEqual({m["vertexFormat"] for m in d["meshes"]}, {"P"})
        self.assertTrue(all(r["steps"][0]["checks"].values()), r["steps"][0]["checks"])

    def test_positions_that_do_not_fit_a_half_are_refused(self):
        base = {"positions": [(0.0, 0.0, 0.0), (1.0, 0.0, 0.0), (0.0, 1.0, 0.0)], "indices": [0, 1, 2]}
        self.assertEqual(len(RM.encode_half_group(base)), 24)
        for bad, why in (((70000.0, 0.0, 0.0), "16-bit floats"), ((65519.0, 0.0, 0.0), "16-bit"), ((float("nan"), 0.0, 0.0), "finite"), ((0.0, float("inf"), 0.0), "finite")):
            with self.assertRaisesRegex(RM.CookError, why):
                RM.encode_half_group(dict(base, positions=[bad] + base["positions"][1:]))

    def test_a_skinned_model_refuses_a_transparent_material(self):
        p = self.mod("d", [{"tool": "animcook", "op": "skeleton", "name": "figure", "gltf": "src/figure.glb"},
                           {"op": "model", "gltf": "src/figure.glb", "skeleton": "figure", "material": "veil", "name": "figure", "stem": "figure"}], {"veil": self.VEIL})
        rigged_figure.write(p.parent / "src" / "figure.glb")
        with self.assertRaisesRegex(steps.StepError, "rigid models only"):
            recipe.run(p, self.kfc, TYPES)

    def test_a_transparent_block_cannot_replace_a_game_material(self):
        p = self.mod("e", [dict(self.STEP, material="veil")], {"veil": dict(self.VEIL, replaces=GAME_MATERIAL)})
        with self.assertRaisesRegex(steps.StepError, "can't replace"):
            recipe.run(p, self.kfc, TYPES)

    def test_a_grid_primitive_with_morph_targets_is_not_silently_flattened(self):
        p = self.mod("morph", [dict(self.STEP, material="veil")], {"veil": self.VEIL})
        doc = doc_for({"name": "pane"})
        axes = struct.pack("<9f", 1, 0, 0, 0, 1, 0, 0, 0, 1)
        doc["buffers"][0]["uri"] = "data:;base64," + base64.b64encode(axes).decode()
        prim = doc["meshes"][0]["primitives"][0]
        for semantic in ("POSITION", "NORMAL"):
            if semantic == "NORMAL":
                prim["attributes"]["NORMAL"] = 0
            prim["targets"] = [{semantic: 0}]
            (p.parent / self.STEP["gltf"]).write_text(json.dumps(doc))
            with self.subTest(semantic=semantic), self.assertRaisesRegex(RM.CookError, "blend shapes"):
                recipe.run(p, self.kfc, TYPES)

    def test_the_mod_id_is_part_of_the_cached_material_identity(self):
        p, _, before, _ = self.cooked("mod-id", [dict(self.STEP, material="veil")], {"veil": dict(self.VEIL, was="pane")})
        self.assertFalse(recipe.needs_cook(p))
        manifest = p.parent.parent / "kiln.mod.json"
        manifest.write_text(json.dumps(dict(json.loads(MANIFEST), id="renamed-mod")))
        self.assertTrue(recipe.needs_cook(p))
        self.run_recipe(p)
        self.assertEqual(before["materials"][0]["material"], block_guid("pane"))
        self.assertEqual(self.model_of(p, "s")["materials"][0]["material"], block_guid("pane", "renamed-mod"))
        self.assertFalse(recipe.needs_cook(p))

    def test_a_cached_mesh_from_before_definition_selection_must_be_rebuilt(self):
        p = self.mod("old-report", [dict(self.STEP, material="veil")], {"veil": {"roughness": 2}})
        (p.parent.parent / "blocks/z.json").write_text(json.dumps({"materials": {"veil": self.VEIL}}))
        report = self.run_recipe(p)
        self.assertFalse(recipe.needs_cook(p))
        for version in (None, 2, 3, 4, 5):
            old = {k: v for k, v in report.items() if k != "materialSelectionVersion"}
            if version is not None:
                old["materialSelectionVersion"] = version
            (p.parent / "cooked/cook-report.json").write_text(json.dumps(old))
            self.assertTrue(recipe.needs_cook(p))

    def test_a_replacement_preceding_a_grid_must_own_an_original_game_key(self):
        for label, target in (("known", GAME_MATERIAL), ("missing", "11111111-0000-4000-8000-000000000002")):
            with self.subTest(label=label):
                step = dict(self.STEP, material="veil", materialMap={"blade": "veil"})
                p = self.mod(label, [step], {"veil": {"replaces": target}})
                (p.parent.parent / "blocks/z.json").write_text(json.dumps({"materials": {"veil": dict(self.VEIL, was="pane")}}))
                self.run_recipe(p)
                model = self.model_of(p, "s")
                expected = (GAME_MATERIAL, "Pbr") if label == "known" else (block_guid("pane"), "Grid")
                self.assertEqual({(m["material"], m["renderEffectId"]) for m in model["materials"]}, {expected})
                self.assertEqual({m["vertexStride"] for m in model["meshes"]}, {24 if label == "known" else 8})
                self.assertFalse(recipe.needs_cook(p))

    def test_a_recipe_override_cannot_redirect_a_grid_to_another_mod(self):
        p = self.mod("owner", [dict(self.STEP, material="veil")], {"veil": dict(self.VEIL, was="pane")})
        p.write_text(json.dumps(dict(json.loads(p.read_text()), mod="mat-mod")))
        self.run_recipe(p)
        self.assertFalse(recipe.needs_cook(p))
        manifest = p.parent.parent / "kiln.mod.json"
        manifest.write_text(json.dumps(dict(json.loads(MANIFEST), id="renamed-mod")))
        self.assertTrue(recipe.needs_cook(p))
        with self.assertRaisesRegex(recipe.RecipeError, "transparent material.*mat-mod.*kiln.mod.json.*renamed-mod"):
            recipe.run(p, self.kfc, TYPES)
        # The pre-existing ordinary override, and authoring without a manifest, still work.
        blocks = p.parent.parent / "blocks/m.json"
        blocks.write_text(json.dumps({"materials": {"veil": {"kind": "metal", "was": "pane"}}}))
        self.run_recipe(p)
        self.assertEqual(self.model_of(p, "s")["materials"][0]["material"], block_guid("pane"))
        self.assertFalse(recipe.needs_cook(p))
        manifest.unlink()
        blocks.write_text(json.dumps({"materials": {"veil": self.VEIL}}))
        self.run_recipe(p)
        self.assertEqual(self.model_of(p, "s")["materials"][0]["material"], block_guid("veil"))
        self.assertFalse(recipe.needs_cook(p))

    def test_a_cook_made_on_windows_is_known_elsewhere(self):
        # a Windows cook before 1.0 named its sources "..\\blocks\\m.json": a mod shipped with its cooked files was cooked again on Linux
        p = self.mod("windows", [dict(self.STEP, material="veil")], {"veil": self.VEIL})
        self.run_recipe(p)
        file = next((p.parent.parent / "assets/cooked").rglob("cook-report.json"))
        report = json.loads(file.read_text())
        self.assertIn("../blocks/m.json", report["sources"])
        report["sources"] = {f.replace("/", "\\"): h for f, h in report["sources"].items()}
        file.write_text(json.dumps(report))
        self.assertFalse(recipe.needs_cook(p))
        blocks = p.parent.parent / "blocks/m.json"
        blocks.write_text(blocks.read_text() + "\n")
        self.assertTrue(recipe.needs_cook(p))

    def test_editing_an_external_lod_buffer_invalidates_the_half_stream(self):
        p = self.mod("buffer", [dict(self.STEP, material="veil", lods=["src/low.gltf"])], {"veil": self.VEIL})
        doc = doc_for({"name": "blade"})
        buf = p.parent / "src/low.bin"
        buf.write_bytes(base64.b64decode(doc["buffers"][0]["uri"].split(",")[1]))
        doc["buffers"][0]["uri"] = buf.name
        (buf.parent / "low.gltf").write_text(json.dumps(doc))
        self.run_recipe(p)
        self.assertFalse(recipe.needs_cook(p))
        buf.write_bytes(struct.pack("<f", 1.5) + buf.read_bytes()[4:])
        self.assertTrue(recipe.needs_cook(p))
        self.run_recipe(p)
        mesh = self.model_of(p, "s")["meshes"][-1]
        blob = (p.parent / "cooked/s.blob").read_bytes()
        self.assertEqual(struct.unpack_from("<e", blob, mesh["vertexDataByteOffset"])[0], -1.5)
        self.assertFalse(recipe.needs_cook(p))

    def test_the_buffer_of_a_mesh_read_once_or_by_a_helper_is_still_a_source(self):
        looks = [dict(self.STEP, guid=f"44444444-0000-4000-8000-{i:012x}", stem=f"l{i}", gltf="src/low.gltf", material=m) for i, m in ((1, "steel"), (2, "brass"), (3, "veil"))]
        for jobs in (1, 3):
            p = self.mod(f"buffer-{jobs}", looks, {"veil": self.VEIL, "steel": {}, "brass": {}})
            doc = doc_for({"name": "blade"})
            buf = p.parent / "src/low.bin"
            buf.write_bytes(base64.b64decode(doc["buffers"][0]["uri"].split(",")[1]))
            doc["buffers"][0]["uri"] = buf.name
            (buf.parent / "low.gltf").write_text(json.dumps(doc))
            with self.subTest(jobs=jobs), mock.patch.object(steps, "model", **({"wraps": steps.model} if jobs == 1 else {"side_effect": AssertionError("made by the cook")})):
                r = recipe.run(p, self.kfc, TYPES, update_manifest=True, jobs=jobs)
                self.assertTrue(r["ok"], json.dumps(r["steps"], indent=1)[:2000])
                self.assertIn("src/low.bin", r["sources"])
                self.assertFalse(recipe.needs_cook(p))
                buf.write_bytes(struct.pack("<f", 1.5) + buf.read_bytes()[4:])
                self.assertTrue(recipe.needs_cook(p))

    def test_an_added_grid_definition_invalidates_a_cached_pbr_mesh(self):
        p = self.mod("new-grid", [dict(self.STEP, material="veil")], {"veil": {}})
        self.run_recipe(p)
        self.assertFalse(recipe.needs_cook(p))
        # Boot reads a.json before m.json. No previously recorded file changed.
        (p.parent.parent / "blocks/a.json").write_text(json.dumps({"materials": {"veil": self.VEIL}}))
        self.assertTrue(recipe.needs_cook(p))
        self.run_recipe(p)
        self.assertEqual({ms["vertexFormat"] for ms in self.model_of(p, "s")["meshes"]}, {"P"})

    def test_a_grid_id_must_belong_to_one_block_even_when_only_one_is_drawn(self):
        for i, other in enumerate(({}, self.VEIL)):
            blocks = {"pane": other, "veil": dict(self.VEIL, was="pane")}
            for name in blocks:
                p = self.mod(f"shared-{i}-{name}", [dict(self.STEP, material=name)], blocks)
                with self.subTest(name=name, i=i), self.assertRaisesRegex(steps.StepError, "same material id"):
                    recipe.run(p, self.kfc, TYPES)
        _, _, d, _ = self.cooked("renamed", [dict(self.STEP, material="veil")], {"veil": dict(self.VEIL, was="pane")})
        self.assertEqual(d["materials"][0]["material"], block_guid("pane"))

    def test_half_rounding_cannot_move_the_mesh_outside_its_bounds(self):
        # The X plane rounds from 1001.26 to 1001.5 in the actual vertex stream.
        p = {"material_slot": 0, "positions": [(1001.26, 0, 0), (1001.26, 0.1, 0), (1001.26, 0, 0.1)], "indices": [0, 1, 2]}
        entry = MB.entry("veil", {"veil": (self.VEIL, "blocks/m.json")}, "mat-mod")
        desc, blob = RM.build([[p]], [entry], {}, "pane")
        d = Decoder(TYPES).decode("keen::RenderModel", RM.encode(TYPES, desc))
        mesh = d["meshes"][0]
        for i in range(mesh["vertexCount"]):
            pos = struct.unpack_from("<3e", blob, mesh["vertexDataByteOffset"] + 8 * i)
            for axis, x in zip("xyz", pos):
                self.assertLessEqual(d["boundingBox"]["min"][axis], x)
                self.assertGreaterEqual(d["boundingBox"]["max"][axis], x)
            for sphere in (mesh["boundingSphere"], d["boundingSphere"]):
                self.assertLessEqual(math.dist(pos, [sphere["center"][axis] for axis in "xyz"]), sphere["radius"])
            self.assertLessEqual(math.hypot(*pos), d["wholeModelRadius"])


class Skinned(Base):
    def test_a_body_draws_with_a_block(self):
        p = self.mod("a", [{"tool": "animcook", "op": "skeleton", "name": "figure", "gltf": "src/figure.glb"},
                           {"op": "model", "gltf": "src/figure.glb", "skeleton": "figure", "material": "skin", "name": "figure", "stem": "figure"}],
                     {"skin": {"kind": "cloth", "tint": "#c08060"}})
        rigged_figure.write(p.parent / "src" / "figure.glb")
        self.run_recipe(p)
        d = self.model_of(p, "figure")
        self.assertTrue(d["materials"])
        self.assertEqual({m["material"] for m in d["materials"]}, {block_guid("skin")})
        self.assertIn("DoubleSided", d["materials"][0]["materialFlags"])
        self.assertTrue(d["skinningData"]["count"])

    def test_a_body_can_use_its_gltfs_materials(self):
        p = self.mod("b", [{"tool": "animcook", "op": "skeleton", "name": "figure", "gltf": "src/figure.glb"},
                           {"op": "model", "gltf": "src/figure.glb", "skeleton": "figure", "materials": "gltf", "materialMap": {"club": "@mat"}, "name": "figure", "stem": "figure"}])
        rigged_figure.write(p.parent / "src" / "figure.glb")
        self.run_recipe(p)
        self.assertEqual({m["material"] for m in self.model_of(p, "figure")["materials"]}, {block_guid("figure.body"), GAME_MATERIAL})
        self.assertTrue((p.parent.parent / "blocks" / "figure.materials.json").exists())


class FromGltf(Base):
    STEP = {"op": "model", "gltf": "src/ember_sword.gltf", "guid": "44444444-0000-4000-8000-000000000005", "mode": "new", "stem": "ember", "materials": "gltf"}

    def test_it_writes_blocks_and_pngs_and_the_model_names_them(self):
        p = self.mod("a", [self.STEP])
        self.run_recipe(p)
        root = p.parent.parent
        doc = json.loads((root / "blocks" / "ember.materials.json").read_text())
        self.assertEqual(doc["format"], 1)
        self.assertEqual(set(doc["materials"]), {"ember.blade", "ember.grip"})
        blade, grip = doc["materials"]["ember.blade"], doc["materials"]["ember.grip"]
        self.assertEqual(blade["kind"], "emissive")
        self.assertTrue((root / blade["albedo"]).read_bytes().startswith(b"\x89PNG"))
        self.assertEqual(blade["metallic"], 0.9)
        self.assertEqual(blade["roughness"], 0.55)
        self.assertEqual(blade["emissive"]["strength"], 6)
        self.assertTrue((root / blade["emissive"]["map"]).exists())
        self.assertEqual(grip["metallic"], 0)
        self.assertEqual(grip["tint"], MB._hex([0.12, 0.06, 0.04]))
        d = self.model_of(p, "ember")
        self.assertEqual([m["material"] for m in d["materials"]], [block_guid("ember.blade"), block_guid("ember.grip")])

    def test_a_map_entry_wins_over_the_gltf(self):
        p = self.mod("b", [dict(self.STEP, materialMap={"grip": "@mat"})])
        self.run_recipe(p)
        self.assertEqual([m["material"] for m in self.model_of(p, "ember")["materials"]], [block_guid("ember.blade"), GAME_MATERIAL])
        # A 33.19 mod ships this file. An ordinary remapping must not change its content.
        made = json.loads((p.parent.parent / "blocks/ember.materials.json").read_text())
        self.assertEqual(set(made["materials"]), {"ember.blade", "ember.grip"})

    def test_a_mapped_grid_does_not_compete_with_its_own_gltf_default(self):
        for name in ("ember.blade", "veil"):
            with self.subTest(name=name):
                p = self.mod("mapped-" + name, [self.STEP])
                self.run_recipe(p)
                doc = json.loads(p.read_text())
                doc["steps"][0]["materialMap"] = {"blade": name}
                p.write_text(json.dumps(doc))
                baked = p.parent.parent / "blocks/generated/mat-mod.json"
                baked.parent.mkdir(parents=True)
                block = dict(Transparent.VEIL)
                if name == "veil":
                    block["was"] = "ember.blade"
                baked.write_text(json.dumps({"materials": {name: block}}))
                self.run_recipe(p)
                got = {m["material"]: m["renderEffectId"] for m in self.model_of(p, "ember")["materials"]}
                self.assertEqual(got, {block_guid("ember.blade"): "Grid", block_guid("ember.grip"): "Pbr"})
                self.assertEqual(set(json.loads((baked.parent.parent / "ember.materials.json").read_text())["materials"]), {"ember.grip"})
                self.assertFalse(recipe.needs_cook(p))

    def test_mapping_every_primitive_retires_the_old_gltf_defaults(self):
        p = self.mod("all-mapped", [self.STEP], {"veil": Transparent.VEIL})
        self.run_recipe(p)
        doc = json.loads(p.read_text())
        doc["steps"][0]["materialMap"] = {"blade": "veil", "grip": "veil"}
        p.write_text(json.dumps(doc))
        self.run_recipe(p)
        self.assertEqual(json.loads((p.parent.parent / "blocks/ember.materials.json").read_text())["materials"], {})
        self.assertFalse(recipe.needs_cook(p))

    def test_gltf_blocks_follow_boot_order_without_invalidating_their_own_cook(self):
        p = self.mod("mixed", [self.STEP])
        self.run_recipe(p)
        self.assertFalse(recipe.needs_cook(p))
        # A file before ember.materials.json changes the block that boot serves.
        first = p.parent.parent / "blocks/a.json"
        first.write_text(json.dumps({"materials": {"ember.blade": Transparent.VEIL}}))
        self.assertTrue(recipe.needs_cook(p))
        self.run_recipe(p)
        got = {m["material"]: m["renderEffectId"] for m in self.model_of(p, "ember")["materials"]}
        self.assertEqual(got, {block_guid("ember.blade"): "Grid", block_guid("ember.grip"): "Pbr"})
        self.assertFalse(recipe.needs_cook(p))
        first.unlink()
        self.assertTrue(recipe.needs_cook(p))
        self.run_recipe(p)
        self.assertFalse(recipe.needs_cook(p))
        (first.parent / "ember.materials.json").unlink()
        self.assertTrue(recipe.needs_cook(p))

    def test_a_later_gltf_step_can_supply_the_first_steps_material(self):
        p = self.mod("later", [dict(ByName.STEP, material="ember.blade"), self.STEP])
        baked = p.parent.parent / "blocks/generated/mat-mod.json"
        baked.parent.mkdir(parents=True)
        baked.write_text(json.dumps({"materials": {"ember.blade": Transparent.VEIL}}))
        self.run_recipe(p)
        self.assertEqual({m["renderEffectId"] for m in self.model_of(p, "s")["materials"]}, {"Pbr"})
        self.assertFalse(recipe.needs_cook(p))

    def test_the_generated_texture_of_a_mixed_model_is_an_output(self):
        step = dict(self.STEP, materialMap={"grip": "veil"})
        p = self.mod("embedded", [step], {"veil": Transparent.VEIL})
        self.run_recipe(p)
        root = p.parent.parent
        block = json.loads((root / "blocks/ember.materials.json").read_text())["materials"]["ember.blade"]
        texture = root / block["albedo"]
        expected = texture.read_bytes()
        self.assertFalse(recipe.needs_cook(p))
        for change in ("delete", "edit"):
            with self.subTest(change=change):
                if change == "delete":
                    texture.unlink()
                else:
                    texture.write_bytes(png_bytes())
                self.assertTrue(recipe.needs_cook(p))
                self.run_recipe(p)
                self.assertEqual(texture.read_bytes(), expected)
                self.assertFalse(recipe.needs_cook(p))

    def test_a_cook_twice_is_the_same_and_not_its_own_source(self):
        p = self.mod("c", [self.STEP])
        self.run_recipe(p)
        first = (p.parent.parent / "blocks" / "ember.materials.json").read_bytes()
        r = self.run_recipe(p)
        self.assertEqual((p.parent.parent / "blocks" / "ember.materials.json").read_bytes(), first)
        self.assertFalse(recipe.needs_cook(p))
        self.assertEqual(set(r["sources"]), {"src/ember_sword.gltf"})

    def test_a_recipe_without_a_material_source_says_so(self):
        p = self.mod("d", [{"op": "model", "gltf": "src/frost_sword.gltf", "stem": "x"}])
        with self.assertRaisesRegex(recipe.RecipeError, "nothing says what to draw"):
            recipe.load(p)

    def test_only_gltf_is_a_value(self):
        p = self.mod("e", [dict(self.STEP, materials="auto")])
        with self.assertRaisesRegex(recipe.RecipeError, "the only value is"):
            recipe.load(p)


def doc_for(material, images=None, samplers=None, extra=None):
    """A minimal one-triangle glTF document with one material, in a temp file."""
    buf = struct.pack("<9f", 0, 0, 0, 1, 0, 0, 0, 1, 0)
    d = {"asset": {"version": "2.0"}, "scene": 0, "scenes": [{"nodes": [0]}], "nodes": [{"mesh": 0}], "materials": [material],
         "meshes": [{"primitives": [{"attributes": {"POSITION": 0}, "material": 0}]}], "accessors": [{"bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3"}],
         "bufferViews": [{"buffer": 0, "byteLength": len(buf)}], "buffers": [{"byteLength": len(buf), "uri": "data:;base64," + base64.b64encode(buf).decode()}]}
    if images:
        d["images"] = images
        d["textures"] = [{"source": i, **({"sampler": 0} if samplers else {})} for i in range(len(images))]
    if samplers:
        d["samplers"] = samplers
    if extra:
        d.update(extra)
    return d


class Mapping(unittest.TestCase):
    """A glTF material, field by field."""

    def block(self, material, images=None, samplers=None):
        with tempfile.TemporaryDirectory() as t:
            root = Path(t)
            (root / "assets" / "src").mkdir(parents=True)
            p = root / "assets" / "src" / "m.gltf"
            p.write_text(json.dumps(doc_for(material, images, samplers)))
            names, blocks, files, warnings = MB.from_gltf(p, root, "m", "assets/cooked/materials")
            self.files = files
            return blocks[names[material.get("name", "material0")]], warnings

    def data_image(self, data=None):
        return {"uri": "data:image/png;base64," + base64.b64encode(data or png_bytes()).decode(), "name": "i"}

    def test_defaults_follow_the_gltf_spec(self):
        b, w = self.block({"name": "x"})
        self.assertEqual((b["metallic"], b["roughness"], b["tint"], b["kind"]), (1, 1, "#ffffff", "metal"))
        self.assertEqual(w, [])

    def test_factors_become_srgb(self):
        b, _ = self.block({"name": "x", "pbrMetallicRoughness": {"baseColorFactor": [0.5, 0.0, 1.0, 1], "metallicFactor": 0, "roughnessFactor": 0.25}})
        self.assertEqual(b["tint"], "#bc00ff")
        self.assertEqual((b["metallic"], b["roughness"]), (0, 0.25))
        self.assertNotIn("kind", b)

    def test_maps(self):
        images = [self.data_image()]
        tex = {"index": 0}
        b, _ = self.block({"name": "x", "pbrMetallicRoughness": {"baseColorTexture": tex, "metallicRoughnessTexture": tex, "roughnessFactor": 0.5}, "normalTexture": {"index": 0, "scale": 2},
                           "occlusionTexture": tex, "emissiveTexture": tex, "emissiveFactor": [1, 0, 0]}, images)
        rel = "assets/cooked/materials/m/i.png"
        self.assertEqual((b["albedo"], b["metallicRoughness"], b["occlusion"]), (rel, rel, rel))
        self.assertEqual(b["roughness"], 0.5)
        self.assertNotIn("metallic", b)
        self.assertEqual(b["normal"], {"map": rel, "strength": 2})
        self.assertEqual(b["emissive"], {"color": "#ff0000", "strength": 1, "map": rel})
        self.assertEqual(self.files, {rel: png_bytes()})

    def test_alpha_modes(self):
        b, _ = self.block({"name": "x", "alphaMode": "MASK", "alphaCutoff": 0.3})
        self.assertEqual((b["kind"], b["alphaTest"]), ("cutout", 0.3))
        b, w = self.block({"name": "x", "alphaMode": "BLEND"})
        self.assertEqual(b["kind"], "dithered")
        self.assertIn("BLEND", w[0])
        self.assertIn("materialMap", w[0])

    def test_large_png_warns_up_to_16384_and_refuses_above(self):
        def png_header(w, h):
            def chunk(t, d):
                return struct.pack(">I", len(d)) + t + d + struct.pack(">I", zlib.crc32(t + d))
            return b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, 6, 0, 0, 0)) + chunk(b"IEND", b"")

        mat = {"name": "x", "pbrMetallicRoughness": {"baseColorTexture": {"index": 0}}}
        for side in (8192, 16384):
            with self.subTest(side=side):
                b, w = self.block(mat, [self.data_image(png_header(side, 4))])
                self.assertEqual(b["albedo"], "assets/cooked/materials/m/i.png")
                self.assertTrue(any(f"{side}x4" in msg for msg in w), w)
        for bad in ((32768, 4), (6, 8), (2, 4)):
            with self.subTest(bad=bad), self.assertRaisesRegex(MB.MaterialError, "power of two"):
                self.block(mat, [self.data_image(png_header(*bad))])

    def test_double_sided_and_uv_scale(self):
        images = [self.data_image()]
        b, _ = self.block({"name": "x", "doubleSided": True, "pbrMetallicRoughness": {"baseColorTexture": {"index": 0, "extensions": {"KHR_texture_transform": {"scale": [2, 3]}}}}}, images)
        self.assertEqual(b["doubleSided"], True)
        self.assertEqual(b["uvScale"], [2, 3])

    def test_what_the_game_cant_do_warns_by_name(self):
        images = [self.data_image()]
        _, w = self.block({"name": "x", "pbrMetallicRoughness": {"baseColorTexture": {"index": 0}}, "extensions": {"KHR_materials_unlit": {}}}, images, samplers=[{"wrapS": 33071}])
        text = " ".join(w)
        self.assertIn("doesn't repeat", text)
        self.assertIn("KHR_materials_unlit", text)

    def test_what_the_game_cant_take_is_refused_by_name(self):
        tex = {"pbrMetallicRoughness": {"baseColorTexture": {"index": 0}}}
        with self.assertRaisesRegex(MB.MaterialError, "not a PNG"):
            self.block({"name": "x", **tex}, [self.data_image(b"\xff\xd8\xffJPEG" + b"0" * 32)])
        with self.assertRaisesRegex(MB.MaterialError, "6x8"):
            self.block({"name": "x", **tex}, [self.data_image(png_bytes(6, 8))])
        with self.assertRaisesRegex(MB.MaterialError, "UV set 1"):
            self.block({"name": "x", "pbrMetallicRoughness": {"baseColorTexture": {"index": 0, "texCoord": 1}}}, [self.data_image()])

    def test_an_external_png_stays_where_it_is(self):
        with tempfile.TemporaryDirectory() as t:
            root = Path(t)
            (root / "src").mkdir()
            (root / "src" / "a.png").write_bytes(png_bytes())
            p = root / "src" / "m.gltf"
            p.write_text(json.dumps(doc_for({"name": "x", "pbrMetallicRoughness": {"baseColorTexture": {"index": 0}}}, [{"uri": "a.png"}])))
            names, blocks, files, _ = MB.from_gltf(p, root, "m", "out")
            self.assertEqual(blocks["m.x"]["albedo"], "src/a.png")
            self.assertEqual(files, {})

    def test_an_image_outside_the_mod_is_refused(self):
        with tempfile.TemporaryDirectory() as t:
            root = Path(t)
            (root / "mod").mkdir()
            (root / "a.png").write_bytes(png_bytes())
            p = root / "m.gltf"
            p.write_text(json.dumps(doc_for({"name": "x", "pbrMetallicRoughness": {"baseColorTexture": {"index": 0}}}, [{"uri": "a.png"}])))
            with self.assertRaisesRegex(MB.MaterialError, "outside the mod's folder"):
                MB.from_gltf(p, root / "mod", "m", "out")

    def test_vertex_colours_turn_on_only_when_they_are_colours(self):
        def doc(colour):
            buf = struct.pack("<9f", 0, 0, 0, 1, 0, 0, 0, 1, 0) + struct.pack("<12f", *(colour * 3))
            d = doc_for({"name": "x"})
            d["meshes"][0]["primitives"][0]["attributes"]["COLOR_0"] = 1
            d["accessors"].append({"bufferView": 1, "componentType": 5126, "count": 3, "type": "VEC4"})
            d["bufferViews"] = [{"buffer": 0, "byteLength": 36}, {"buffer": 0, "byteOffset": 36, "byteLength": 48}]
            d["buffers"] = [{"byteLength": len(buf), "uri": "data:;base64," + base64.b64encode(buf).decode()}]
            return d
        with tempfile.TemporaryDirectory() as t:
            p = Path(t) / "m.gltf"
            p.write_text(json.dumps(doc((1.0, 1.0, 1.0, 1.0))))
            self.assertNotIn("vertexColor", MB.from_gltf(p, t, "m", "o")[1]["m.x"])
            p.write_text(json.dumps(doc((1.0, 0.0, 0.0, 1.0))))
            self.assertTrue(MB.from_gltf(p, t, "m", "o")[1]["m.x"]["vertexColor"])


def vfxcook():
    out = os.environ.get("KILN_OUT")
    tool = Path(out) / "vfxcook" / "bin" / "kiln-vfxcook" if out else None
    return tool if tool and tool.exists() else None


FLAGS = ["Tessellated", "AlphaTested", "DoubleSided", "DisableShadows", "CanDissolve", "Translucent", "Foliage", "HashedAlpha"]


class SharedCases(Base):
    """schema/fixtures/material-readers.json, which every reader of a mod's materials is held to. With kiln-vfxcook built, the game's start itself too."""

    def test_a_mods_materials_mean_what_the_games_start_makes_of_them(self):
        shared = json.loads((REPO / "schema/fixtures/material-readers.json").read_text(encoding="utf-8"))
        self.assertEqual(shared["gameMaterial"], GAME_MATERIAL)
        for i, case in enumerate(shared["cases"]):
            with self.subTest(case["say"]):
                root = Path(self.tmp.name) / f"shared-{i}"
                for file, text in case["files"].items():
                    path = root / "blocks" / file
                    path.parent.mkdir(parents=True, exist_ok=True)
                    path.write_bytes(text.encode())
                (root / "kiln.mod.json").write_text(json.dumps({"id": shared["mod"], "version": "1.0.0", "side": "both", "clients": "mod"}))
                want = {n: (GAME_MATERIAL if m["id"] == GAME_MATERIAL else block_guid(m["id"], shared["mod"]), m["effect"]) for n, m in case["serves"].items()}
                if vfxcook():
                    out = Path(self.tmp.name) / f"shared-out-{i}"
                    subprocess.run([str(vfxcook()), "cook", "--mod", str(root), "--out", str(out), "--kfc", str(self.kfc.path)], capture_output=True, text=True)  # it has no shaders to read
                    report = json.loads((out / "report.json").read_text())
                    self.assertEqual({m["name"]: (m["guid"], m.get("effect", "Pbr")) for m in report["materials"]}, want, report["errors"])
                blocks = MB.read_blocks(root, resolve_replacement=lambda _, guid: guid.lower() == GAME_MATERIAL)
                got = {n: MB.entry(n, blocks, shared["mod"]) for n in want}
                self.assertEqual({n: (e["material"], e["renderEffectId"]) for n, e in got.items()}, want)


@unittest.skipUnless(vfxcook(), "kiln-vfxcook isn't built")
class AgainstTheBuilder(Base):
    def cook(self, mod_dir, expected=0, *, kfc=None):
        out = Path(self.tmp.name) / ("out-" + Path(mod_dir).name)
        args = ["--kfc", str(kfc)] if kfc else []
        p = subprocess.run([str(vfxcook()), "cook", "--mod", str(mod_dir), "--out", str(out), *args], capture_output=True, text=True)
        self.assertEqual(p.returncode, expected, p.stderr)
        return json.loads((out / "report.json").read_text())

    def test_grid_and_game_replacement_keep_their_distinct_ids(self):
        # A game replacement never owns a mod ID, even if a Grid has the replacement's name as its old name.
        for old in ("pane", "steel"):
            with self.subTest(old=old):
                step = dict(ByName.STEP, material="steel", materialMap={"blade": "veil"}, lods=["src/frost_sword.gltf"], pixelSizes=[0, 0.02])
                p = self.mod(f"reskin-{old}", [step], {"steel": {"replaces": GAME_MATERIAL}, "veil": dict(Transparent.VEIL, was=old)})
                report = self.cook(p.parent.parent, kfc=self.kfc.path)
                built = {m["guid"]: m.get("effect", "Pbr") for m in report["materials"]}
                self.assertEqual(built, {GAME_MATERIAL: "Pbr", block_guid(old): "Grid"})
                self.run_recipe(p)
                model = self.model_of(p, "s")
                self.assertEqual({m["material"]: m["renderEffectId"] for m in model["materials"]}, built)
                self.assertEqual(sorted(m["vertexStride"] for m in model["meshes"]), [8, 8, 24, 24])
                self.assertFalse(recipe.needs_cook(p))

    def test_a_rejected_old_name_cannot_hide_a_renamed_grid(self):
        p = self.mod("unclaimed", [dict(ByName.STEP, material="veil")], {"pane": {"roughness": 2}, "veil": dict(Transparent.VEIL, was="pane")})
        report = self.cook(p.parent.parent, expected=1)
        self.assertEqual([(m["name"], m["guid"], m["effect"]) for m in report["materials"]], [("veil", block_guid("pane"), "Grid")])
        self.run_recipe(p)
        model = self.model_of(p, "s")
        self.assertEqual({(m["material"], m["renderEffectId"]) for m in model["materials"]}, {(block_guid("pane"), "Grid")})
        self.assertFalse(recipe.needs_cook(p))

    def test_a_mixed_mesh_uses_the_first_admitted_ordinary_definition(self):
        step = dict(ByName.STEP, material="steel", materialMap={"blade": "veil"}, lods=["src/frost_sword.gltf"], pixelSizes=[0, 0.02])
        p = self.mod("mixed-claims", [step], {"steel": {"roughness": 2}, "veil": Transparent.VEIL})
        root = p.parent.parent
        (root / "blocks/z.json").write_text('{"materials":{"steel":{"kind":"cloth","was":"grip"}}}')
        report = self.cook(root, expected=1)
        built = {m["guid"]: m.get("effect", "Pbr") for m in report["materials"]}
        self.assertEqual(built, {block_guid("grip"): "Pbr", block_guid("veil"): "Grid"})
        self.run_recipe(p)
        model = self.model_of(p, "s")
        self.assertEqual({m["material"]: m["renderEffectId"] for m in model["materials"]}, built)
        self.assertIn("DoubleSided", next(m["materialFlags"] for m in model["materials"] if m["renderEffectId"] == "Pbr"))
        self.assertEqual(sorted(m["vertexStride"] for m in model["meshes"]), [8, 8, 24, 24])
        self.assertFalse(recipe.needs_cook(p))

    def test_a_grid_without_an_admitted_definition_cannot_produce_a_mesh(self):
        for i, bad in enumerate(({"kind": "transparent"}, dict(Transparent.VEIL, roughness=0.5), dict(Transparent.VEIL, shaderConstants=[1e39]))):
            with self.subTest(block=bad):
                p = self.mod(f"no-grid-{i}", [dict(ByName.STEP, material="veil")], {"veil": bad})
                report = self.cook(p.parent.parent, expected=1)
                self.assertEqual([], report["materials"])
                with self.assertRaisesRegex(steps.StepError, "veil"):
                    self.run_recipe(p)
                self.assertFalse((p.parent / "cooked/s.bin").exists())

    def test_an_ordinary_block_beside_a_grid_cooks_as_it_does_without_one(self):
        # Boot refuses the first one's roughness and the second one's id: the author's errors, not the cook's, with or without a Grid in the mod.
        for grid in (False, True):
            for name, blocks in (("rough", {"steel": {"roughness": 2}}), ("alias", {"old": {}, "steel": {"was": "old"}})):
                with self.subTest(grid=grid, name=name):
                    p = self.mod(f"plain-{name}-{grid}", [dict(ByName.STEP, material="steel")], blocks | ({"veil": Transparent.VEIL} if grid else {}))
                    self.run_recipe(p)
                    self.assertEqual({(m["material"], m["renderEffectId"]) for m in self.model_of(p, "s")["materials"]},
                                     {(block_guid("old" if name == "alias" else "steel"), "Pbr")})

    def test_a_refused_ordinary_block_whose_id_a_transparent_block_asks_for_does_not_cook(self):
        # Boot serves neither (no shader, a roughness of 2), so a mesh of either would name a material that isn't there.
        p = self.mod("contested", [dict(ByName.STEP, material="steel")], {"steel": {"roughness": 2}, "veil": {"kind": "transparent", "was": "steel"}})
        self.assertEqual([], self.cook(p.parent.parent, expected=1)["materials"])
        with self.assertRaisesRegex(steps.StepError, "steel"):
            self.run_recipe(p)

    def test_a_replacement_boot_refuses_does_not_fall_back_to_another_refused_definition(self):
        # Random mods whose mesh once named a material boot doesn't serve, kept as they were generated (v1-glass review 10). GONE is no material of the game.
        GONE = "11111111-0000-4000-8000-000000000002"
        for i, (name, files) in enumerate((
            ("steel", {"m.json": {"steel": {"roughness": 2}, "veil": Transparent.VEIL}, "z.json": {"steel": {"replaces": GONE}}}),
            ("veil", {"c.json": {"veil": {"replaces": GONE}, "pane": {"kind": "transparent", "shader": "a.spv", "was": "grip"}, "steel": {}},
                      "a.json": {"veil": {"kind": "Transparent", "shader": "a.spv", "was": "veil"}, "steel": {"was": ""}}}),
            ("pane", {"a.json": {"pane": {"replaces": GAME_MATERIAL, "roughness": 2}, "steel": {"kind": "metal", "was": "pane"}},
                      "B.JsOn": {"veil": {}, "steel": {"kind": "transparent", "shader": "a.spv"}, "pane": {"kind": "cutout", "was": "veil"},
                                 "grip": {"kind": "cloth", "replaces": GAME_MATERIAL}}}),
            ("grip", {"c.json": {"pane": {"kind": "metal", "replaces": GAME_MATERIAL}, "grip": {"replaces": GAME_MATERIAL, "roughness": 2}},
                      "a.json": {"veil": {"kind": "transparent", "shader": "a.spv", "replaces": GAME_MATERIAL}, "pane": {"kind": "cutout", "nonsense": 1},
                                 "grip": {"kind": "metal", "was": ""}}}),
            ("steel", {"a.json": {"grip": {}, "steel": {"kind": "cloth", "was": "grip"}, "pane": {"kind": "transparent", "shader": "a.spv", "was": ""}},
                       "c.json": {"grip": {"kind": "cloth"}, "steel": {"kind": "cloth", "replaces": GONE}, "pane": {"kind": "transparent", "shader": "a.spv"}},
                       "B.JsOn": {"pane": {"kind": "transparent", "shader": "a.spv", "replaces": GAME_MATERIAL}}}),
        )):
            with self.subTest(i=i, name=name):
                p = self.mod(f"no-target-{i}", [dict(ByName.STEP, material=name)])
                root = p.parent.parent
                (root / "blocks").mkdir()
                for file, materials in files.items():
                    (root / "blocks" / file).write_text(json.dumps({"materials": materials}))
                self.assertNotIn(name, [m["name"] for m in self.cook(root, expected=1, kfc=self.kfc.path)["materials"]])
                with self.assertRaisesRegex(steps.StepError, name):
                    self.run_recipe(p)

    def test_a_mod_without_a_grid_follows_boot_too(self):
        # What boot serves for "steel", and what a model that names it must draw with. Only the author's own errors keep the id boot refused.
        GONE = "11111111-0000-4000-8000-000000000002"
        for i, (files, served) in enumerate((
            ({"a.json": {"steel": {"replaces": GAME_MATERIAL, "kind": "cloth"}}}, True),
            ({"a.json": {"steel": {"roughness": 2}}, "z.json": {"steel": {"kind": "cutout", "was": "grip"}}}, True),
            ({"a.json": {"steel": {"replaces": GONE}}, "z.json": {"steel": {"kind": "metal"}}}, True),
            ({"a.json": {"steel": {"replaces": GONE}}}, False),
            ({"a.json": {"pane": {"replaces": GAME_MATERIAL}, "steel": {"replaces": GAME_MATERIAL}}}, False),
        )):
            with self.subTest(i=i):
                p = self.mod(f"plain-{i}", [dict(ByName.STEP, material="steel")])
                root = p.parent.parent
                (root / "blocks").mkdir()
                for file, materials in files.items():
                    (root / "blocks" / file).write_text(json.dumps({"materials": materials}))
                built = {m["name"]: m for m in self.cook(root, expected=int(i > 0), kfc=self.kfc.path)["materials"]}
                self.assertEqual("steel" in built, served)
                self.run_recipe(p)
                got = {(m["material"], *sorted(m["materialFlags"])) for m in self.model_of(p, "s")["materials"]}
                if served:
                    self.assertEqual(got, {(built["steel"]["guid"], *sorted(FLAGS[b] for b in range(8) if built["steel"]["renderFlags"] >> b & 1))})
                else:
                    self.assertEqual({g for g, *_ in got}, {files["a.json"]["steel"]["replaces"]})

    def test_a_file_in_a_windows_code_page_is_read_as_boot_reads_it(self):
        for i, (text, served) in enumerate(((b'// f\xfcr das Haus\n{"materials": {"steel": {"kind": "cutout"}}}', True),
                                            (b'{"materials": {"steel": {"kind": "cutout", "comment": "f\xfcr das Haus"}}}', False))):
            with self.subTest(served=served):
                p = self.mod(f"page-{i}", [dict(ByName.STEP, material="steel")], {})
                (p.parent.parent / "blocks/m.json").write_bytes(text)
                self.assertEqual([m["name"] for m in self.cook(p.parent.parent, expected=int(not served))["materials"]], ["steel"] * served)
                if served:
                    self.run_recipe(p)
                    self.assertEqual({m["material"] for m in self.model_of(p, "s")["materials"]}, {block_guid("steel")})
                else:
                    with self.assertRaisesRegex(steps.StepError, "m.json: the byte 0xfc is not UTF-8"):
                        recipe.run(p, self.kfc, TYPES)

    def test_a_file_boot_passes_over_stops_only_the_names_it_alone_has(self):
        # The game's start passes over such a file alone: the mod's other files are served, so their materials cook.
        for i, text in enumerate((b'{"items": {"bell": {"name": "Gl\xf6ckchen"}}}', b'{"items": {"bell": {"weight": 1e999}}}', b'{"materials": {"brass": {"comment": "f\xfcr"}}}',
                                  b'{"materials": {"steel": {"kind": "cloth", "comment": "f\xfcr"}}}', b'{"materials": {"steel": {"replaces": "%s", "comment": "f\xfcr"}}}' % GAME_MATERIAL.encode())):
            with self.subTest(text=text):
                p = self.mod(f"beside-{i}", [dict(ByName.STEP, material="steel")], {"steel": {"kind": "cutout"}})
                (p.parent.parent / "blocks/a.json").write_bytes(text)
                built, = self.cook(p.parent.parent, expected=1)["materials"]
                self.run_recipe(p)
                self.assertEqual({(m["material"], *sorted(m["materialFlags"])) for m in self.model_of(p, "s")["materials"]},
                                 {(built["guid"], *sorted(FLAGS[b] for b in range(8) if built["renderFlags"] >> b & 1))})

    def test_a_dropped_definition_of_another_name_does_not_refuse_the_served_grid(self):
        p = self.mod("served", [dict(ByName.STEP, material="veil")], {"steel": {"roughness": 2}, "veil": dict(Transparent.VEIL, was="steel")})
        root = p.parent.parent
        (root / "blocks/z.json").write_text('{"materials":{"steel":{"kind":"metal"}}}')
        self.assertEqual([(block_guid("steel"), "Grid")], [(m["guid"], m["effect"]) for m in self.cook(root, expected=1)["materials"]])
        self.run_recipe(p)
        self.assertEqual({(m["material"], m["renderEffectId"]) for m in self.model_of(p, "s")["materials"]}, {(block_guid("steel"), "Grid")})

    def test_a_blocks_file_with_a_byte_order_mark(self):
        p = self.mod("bom", [dict(ByName.STEP, material="veil")], {"veil": Transparent.VEIL})
        blocks = p.parent.parent / "blocks/m.json"
        blocks.write_bytes(b"\xef\xbb\xbf" + blocks.read_bytes())
        self.assertEqual([block_guid("veil")], [m["guid"] for m in self.cook(p.parent.parent)["materials"]])
        self.run_recipe(p)
        self.assertEqual(self.model_of(p, "s")["materials"][0]["material"], block_guid("veil"))

    def test_quoted_commas_in_grid_identity_are_literal(self):
        old = "pane,] }"
        p = self.mod("quoted", [dict(ByName.STEP, material="veil")], {"veil": dict(Transparent.VEIL, was=old)})
        report = self.cook(p.parent.parent)
        self.assertEqual(report["materials"][0]["guid"], block_guid(old))
        self.run_recipe(p)
        self.assertEqual(self.model_of(p, "s")["materials"][0]["material"], block_guid(old))

    def test_repeated_nested_fields_use_boot_order(self):
        for i, (fields, expect_grid) in enumerate((('"width":false,"width":0.1', False), ('"color":null', True))):
            with self.subTest(fields=fields):
                p = self.mod(f"nested-{i}", [dict(ByName.STEP, material="veil")],
                             block_text='{"materials":{"veil":{"kind":"metal","dissolve":{' + fields + '}}}}')
                root = p.parent.parent
                (root / "blocks/z.json").write_text(json.dumps({"materials": {"veil": dict(Transparent.VEIL, was="pane")}}))
                report = self.cook(root, expected=int(expect_grid))
                built = [(m["guid"], m.get("effect", "Pbr")) for m in report["materials"]]
                self.assertEqual(built, [(block_guid("pane"), "Grid")] if expect_grid else [(block_guid("veil"), "Pbr")])
                self.run_recipe(p)
                self.assertEqual({(m["material"], m["renderEffectId"]) for m in self.model_of(p, "s")["materials"]}, set(built))

    def test_repeated_sections_and_fields_select_the_same_grid_for_mesh_and_particles(self):
        for i, document in enumerate((
            '{"materials":{"pane":{}},"materials":{"veil":{"kind":"transparent","was":"pane","shader":"veil.spv"}}}',
            '{"materials":{"veil":{"kind":"transparent","was":"pane","shader":null,"shader":"veil.spv"}}}',
            '{"materials":{"veil":{"kind":"transparent","was":"pane","shader":false,"shader":"veil.spv"}}}',
        )):
            with self.subTest(document=document):
                p = self.mod(f"repeated-{i}", [dict(ByName.STEP, material="veil")], block_text=document)
                root = p.parent.parent
                (root / "blocks/a.json").write_text('{"vfx":{"mist":{"particles":[{"burst":1,"material":"veil"}]}}}')
                (root / "blocks/z.json").write_text('{"materials":{"veil":{"kind":"metal"}}}')
                report = self.cook(root, expected=1)
                self.assertEqual([(m["name"], m["guid"], m["effect"]) for m in report["materials"]], [("veil", block_guid("pane"), "Grid")])
                self.assertFalse(report["blocks"])
                self.assertEqual(len(report["errors"]), 1)
                self.assertIn("particles[0].material", report["errors"][0])
                self.run_recipe(p)
                model = self.model_of(p, "s")
                self.assertEqual({(m["material"], m["renderEffectId"]) for m in model["materials"]}, {(block_guid("pane"), "Grid")})

    def test_an_ordinary_duplicates_winning_id_cannot_be_used_by_a_grid(self):
        # The rejected steel should not hide its later successful claim on pane.
        # A model of veil would fetch that Pbr record through the Grid vertex path.
        p = self.mod("alias-id", [dict(ByName.STEP, material="veil")], {"steel": {"roughness": 2}})
        root = p.parent.parent
        (root / "blocks/z.json").write_text(json.dumps({"materials": {"steel": {"was": "pane"}, "veil": dict(Transparent.VEIL, was="pane")}}))
        report = self.cook(root, expected=1)
        self.assertEqual([(m["name"], m["guid"], m.get("effect", "Pbr")) for m in report["materials"]], [("steel", block_guid("pane"), "Pbr")])
        with self.assertRaisesRegex(steps.StepError, "same material id"):
            self.run_recipe(p)

    def test_a_supplied_archive_selects_the_same_replacement_or_grid_for_particles_and_models(self):
        for label, target in (("present", GAME_MATERIAL), ("absent", "11111111-0000-4000-8000-000000000002")):
            with self.subTest(label=label):
                p = self.mod(label, [dict(ByName.STEP, material="veil")], {"veil": {"replaces": target}})
                root = p.parent.parent
                (root / "blocks/z.json").write_text(json.dumps({"materials": {"veil": dict(Transparent.VEIL, was="pane")},
                                                               "vfx": {"mist": {"particles": [{"burst": 1, "material": "veil"}]}}}))
                self.run_recipe(p)
                model = self.model_of(p, "s")
                report = self.cook(root, expected=int(label == "absent"), kfc=self.kfc.path)
                self.assertEqual([(m["guid"], m.get("effect", "Pbr")) for m in report["materials"]],
                                 [(model["materials"][0]["material"], model["materials"][0]["renderEffectId"])])
                self.assertEqual([b["name"] for b in report["blocks"]], ["mist"] if label == "present" else [])
                if label == "absent":
                    self.assertTrue(any("particles[0].material" in e for e in report["errors"]))
                    self.assertTrue(any("veil.replaces" in e for e in report["errors"]))

    def test_the_flags_a_model_is_cooked_with_are_the_ones_the_builder_writes(self):
        blocks = {k: {"kind": k} for k in MB.KINDS if k not in MB.EFFECTS}  # a transparent block's effect and flags: test_a_transparent_block_builds_grid
        blocks.update({"plain": {}, "two": {"doubleSided": True}, "noshadow": {"shadows": False}, "cut": {"alphaTest": 0.25}, "uncut": {"kind": "cutout", "alphaTest": False},
                       "melt": {"dissolve": True}, "through": {"translucent": 0.5}, "solid": {"kind": "foliage", "translucent": 0, "doubleSided": False}})
        p = self.mod("flags", [dict(ByName.STEP, material="plain")], blocks)
        report = self.cook(p.parent.parent)
        built = {m["name"]: m for m in report["materials"]}
        for name, block in blocks.items():
            want = {FLAGS[i] for i in range(8) if built[name]["renderFlags"] >> i & 1}
            self.assertEqual(set(MB.flags_of(block)), want, name)
            self.assertEqual(built[name]["guid"], block_guid(name), name)

    def test_a_transparent_block_builds_grid(self):
        # The model's material entry and the builder's record agree: effect Grid, no flags, the block's GUID (tools/vfxcook/tests/test_material.py Transparent)
        blocks = {"veil": Transparent.VEIL, "steel": {"kind": "metal"}}
        p = self.mod("grid", [dict(ByName.STEP, materialMap={"blade": "veil", "grip": "steel"})], blocks)
        (p.parent.parent / "shaders").mkdir()
        (p.parent.parent / "shaders" / "veil.spv").write_bytes(struct.pack("<5I", 0x07230203, 0x00010500, 0, 1, 0))
        self.run_recipe(p)
        d = self.model_of(p, "s")
        report = self.cook(p.parent.parent)
        self.assertEqual(report["errors"], [])
        built = {m["name"]: m for m in report["materials"]}
        model = {m["material"]: m for m in d["materials"]}
        self.assertEqual(built["veil"]["guid"], block_guid("veil"))
        self.assertEqual((built["veil"]["effect"], built["veil"]["renderFlags"], built["veil"]["pipelines"]), ("Grid", 0, ["GridRfx_Transparent_GpuCulling2_Instanced"]))
        self.assertEqual((model[block_guid("veil")]["renderEffectId"], model[block_guid("veil")]["materialFlags"]), ("Grid", []))
        self.assertNotIn("effect", built["steel"])
        self.assertEqual(model[block_guid("steel")]["renderEffectId"], "Pbr")

    def test_rejected_declarations_do_not_choose_a_later_materials_vertex_format(self):
        grid = dict(Transparent.VEIL, was="pane")
        metal = {"kind": "metal"}
        step = dict(ByName.STEP, material="veil", lods=["src/frost_sword.gltf"], pixelSizes=[0, 0.02])
        for i, (first, second, version) in enumerate([
            ({"kind": "transparent"}, metal, 1), (dict(grid, albedo="a.png"), metal, 1),
            (dict(grid, shaderConstants=[1e39]), metal, 1), (grid, metal, 2),
            (dict(metal, shader=None), grid, 1), (dict(metal, roughness=2), grid, 1),
            (dict(grid, kind="Transparent"), grid, 1), (dict(metal, normal={"map": "a.png", "strength": -1}), grid, 1),
            (dict(metal, typo=True), grid, 1), (dict(metal, tint="blue"), grid, 1),
            (dict(metal, was=""), grid, 1), (dict(metal, uvScale=[1, -1]), grid, 1),
            (dict(metal, was="grip"), grid, 1),
        ]):
            with self.subTest(first=first, version=version):
                p = self.mod(f"rejected{i}", [step], block_text=json.dumps({"format": version, "materials": {"grip": {}, "veil": first}}))
                root = p.parent.parent
                (root / "blocks/z.json").write_text(json.dumps({"materials": {"veil": second}}))
                report = self.cook(root, expected=1)
                self.assertTrue(report["errors"])
                built = next(m for m in report["materials"] if m["name"] == "veil")
                self.run_recipe(p)
                model = self.model_of(p, "s")
                self.assertEqual({(m["material"], m["renderEffectId"]) for m in model["materials"]}, {(built["guid"], built.get("effect", "Pbr"))})
                self.assertEqual(len(model["lods"]), 2)
                self.assertEqual({m["vertexStride"] for m in model["meshes"]}, {8 if second == grid else 24})
                self.assertFalse(recipe.needs_cook(p))

    def test_sdk_materials_follow_boot_precedence_and_invalidate_the_pair(self):
        p = self.mod("baked", [dict(ByName.STEP, materialMap={"blade": "veil", "grip": "steel"})], {"steel": {}})
        root = p.parent.parent
        baked = root / "blocks/generated/mat-mod.json"
        baked.parent.mkdir()
        baked.write_text(json.dumps({"format": 1, "materials": {"veil": dict(Transparent.VEIL, was="pane"), "steel": Transparent.VEIL}}))
        report = self.cook(root)
        built = {m["name"]: m for m in report["materials"]}
        self.assertEqual(set(built), {"veil", "steel"})
        self.assertNotIn("effect", built["steel"])  # the data file wins
        self.assertEqual((built["veil"]["effect"], built["veil"]["guid"]), ("Grid", block_guid("pane")))
        self.assertFalse(built["veil"]["hook"])  # missing file keeps the tinted material
        self.assertTrue(any("shaders/veil.spv" in w for w in report["warnings"]))
        self.run_recipe(p)
        d = self.model_of(p, "s")
        self.assertEqual({m["material"]: m["renderEffectId"] for m in d["materials"]}, {block_guid("pane"): "Grid", block_guid("steel"): "Pbr"})
        self.assertEqual({ms["vertexStride"] for ms in d["meshes"]}, {8, 24})
        self.assertFalse(recipe.needs_cook(p))
        baked.write_text(json.dumps({"format": 1, "materials": {"veil": {"was": "pane"}}}))
        self.assertTrue(recipe.needs_cook(p))
        self.run_recipe(p)
        self.assertEqual({ms["vertexStride"] for ms in self.model_of(p, "s")["meshes"]}, {24})
        baked.unlink()
        self.assertTrue(recipe.needs_cook(p))
        with self.assertRaisesRegex(steps.StepError, "'veil' is neither.*blocks/generated"):
            recipe.run(p, self.kfc, TYPES)

    def test_blocks_made_from_a_gltf_build(self):
        p = self.mod("made", [FromGltf.STEP])
        self.run_recipe(p)
        report = self.cook(p.parent.parent)
        self.assertEqual({m["name"] for m in report["materials"]}, {"ember.blade", "ember.grip"})
        self.assertEqual(report["errors"], [])

    def test_data_file_extension_matches_the_sdk_on_every_platform(self):
        p = self.mod("case", [dict(ByName.STEP, material="veil")])
        root = p.parent.parent
        baked = root / "blocks/generated/mat-mod.json"
        baked.parent.mkdir(parents=True)
        baked.write_text(json.dumps({"materials": {"veil": {}}}))
        self.run_recipe(p)
        self.assertFalse(recipe.needs_cook(p))
        (root / "blocks/First.JsOn").write_text(json.dumps({"materials": {"veil": dict(Transparent.VEIL, was="pane")}}))
        built = self.cook(root)["materials"]
        with self.subTest(reader="builder"):
            self.assertEqual([(m["guid"], m.get("effect")) for m in built], [(block_guid("pane"), "Grid")])
        with self.subTest(reader="cache"):
            self.assertTrue(recipe.needs_cook(p))
        self.run_recipe(p)
        self.assertEqual({(m["material"], m["renderEffectId"]) for m in self.model_of(p, "s")["materials"]}, {(block_guid("pane"), "Grid")})
        self.assertFalse(recipe.needs_cook(p))

    def test_baked_files_follow_boot_and_managed_ordinal_order(self):
        p = self.mod("ordinal", [dict(ByName.STEP, material="veil")])
        root = p.parent.parent
        baked = root / "blocks/generated"
        baked.mkdir(parents=True)
        # U+10000 starts with D800 in UTF-16 and sorts before E000 on the client.
        (baked / "\U00010000.json").write_text(json.dumps({"materials": {"veil": Transparent.VEIL}}))
        (baked / "\ue000.json").write_text(json.dumps({"materials": {"veil": {}}}))
        self.run_recipe(p)
        with self.subTest(reader="model"):
            self.assertEqual({m["renderEffectId"] for m in self.model_of(p, "s")["materials"]}, {"Grid"})
        with self.subTest(reader="builder"):
            self.assertEqual([m.get("effect") for m in self.cook(root)["materials"]], ["Grid"])


if __name__ == "__main__":
    unittest.main()
