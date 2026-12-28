# SPDX-License-Identifier: MIT
"""MaterialBlock: the writer, the builder and the budget, against tools/kfc.

    python3 -m unittest discover -s tools/vfxcook/tests -p 'test_material*' -v

No game files are needed. With the installed client (read only; skipped when absent): all of its materials read and rewrite byte for byte through the builder's own
code, the rules in kfc.material hold for every one of them, and what the budget assumes about this build holds. Nothing from the game is written anywhere but a temp folder.

What this can't show: how a material looks in the game. tools/vfxcook/tests/material_gpu.py runs the game's own G-buffer shader over them on a real GPU, offscreen.
"""
import json
import math
import os
import struct
import sys
import tempfile
import unittest
import uuid
import zlib
from pathlib import Path

from test_vfxcook import DEC, ENC, GAME, HAS_GAME, NS, REPO, Base, Mod, cook, png, run, validate
from kfc import material as checks
from kfc.contenthash import content_hash

MATERIAL = "keen::RenderMaterialResource"
HOLE = "tex/hole.png"
# The header of a SPIR-V module, all the builder reads of a surface hook here: what runs it is kiln.ui's to check when it links the hook.
SPV = struct.pack("<5I", 0x07230203, 0x00010500, 0, 1, 0)
GRID_PIPELINE = "GridRfx_Transparent_GpuCulling2_Instanced"


def checker(w, h, a=255):
    """A PNG with two colours, the second alpha `a`: enough to tell channels and alpha apart."""
    import zlib

    def chunk(t, d):
        return struct.pack(">I", len(d)) + t + d + struct.pack(">I", zlib.crc32(t + d))
    rows = bytearray()
    for y in range(h):
        rows.append(0)
        for x in range(w):
            rows += bytes((255, 128, 32, 255)) if (x // 4 + y // 4) % 2 else bytes((16, 64, 200, a))
    return b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, 6, 0, 0, 0)) + chunk(b"IDAT", zlib.compress(bytes(rows))) + chunk(b"IEND", b"")


def painted(w, h, pixel):
    """A PNG from pixel(x, y) -> (r, g, b, a)."""
    rows = b"".join(b"\0" + b"".join(bytes(pixel(x, y)) for x in range(w)) for y in range(h))
    head = png(w, h)
    at = head.index(b"IDAT") - 4
    data = zlib.compress(rows)
    return head[:at] + struct.pack(">I", len(data)) + b"IDAT" + data + struct.pack(">I", zlib.crc32(b"IDAT" + data)) + head[-12:]


class MatMod(Mod):
    def __init__(self, root, mod_id, materials, vfx=None, **kw):
        doc = {"format": 1, "materials": materials}
        if vfx:
            doc["vfx"] = vfx
        super().__init__(root, mod_id, None, raw_doc=json.dumps(doc), **kw)


def guid_of(mod, name):
    return str(uuid.uuid5(NS, f"{mod}:material:{name}"))


def blocks_in(c):
    return {m["name"]: m for m in c.report["materials"]}


def decoded(c, mod, name):
    return c.decoded(guid_of(mod, name), MATERIAL)


def block_fields(v):
    d = bytes(v["data"]) if isinstance(v["data"], list) else bytes.fromhex(v["data"]["bytes"])
    f = lambda o: struct.unpack_from("<f", d, o)[0]
    u = lambda o: struct.unpack_from("<I", d, o)[0]
    return d, f, u


def bc1_endpoints(block):
    """The two colours of a BC1 block, 0..1 by channel."""
    c0, c1 = struct.unpack_from("<2H", block)
    def rgb(c):
        return ((c >> 11) / 31, ((c >> 5) & 63) / 63, (c & 31) / 31)
    return rgb(c0), rgb(c1)


def bc4_pixels(blob, w, h):
    """Level 0 of a BC4 chain as the graphics chip reads it: rows of 0..1."""
    out = [[0.0] * w for _ in range(h)]
    for by in range(h // 4):
        for bx in range(w // 4):
            at = (by * (w // 4) + bx) * 8
            a, b = blob[at] / 255, blob[at + 1] / 255
            if a > b:
                values = [a, b] + [((7 - i) * a + i * b) / 7 for i in range(1, 7)]
            else:
                values = [a, b] + [((5 - i) * a + i * b) / 5 for i in range(1, 5)] + [0.0, 1.0]
            bits = int.from_bytes(blob[at + 2:at + 8], "little")
            for i in range(16):
                out[by * 4 + i // 4][bx * 4 + i % 4] = values[bits >> 3 * i & 7]
    return out


def tinted(albedo, colours, masks):
    """What the game's G-buffer shader makes of an albedo (docs/re/vfx.md 5.4): colours as the instance has them, 0..255; masks by bit."""
    t = [sum(colours[i][k] / 255 * m for i, m in masks.items()) for k in range(3)] + [sum(masks.values())]
    if t[3] <= 0:
        return list(albedo)
    keep = min(max(1 - t[3], 0), 1)
    return [a * (keep + t[k]) for k, a in enumerate(albedo)]


def bc7_flat(block):
    """The colour of a BC7 block all of whose pixels are one, 0..1 by channel: bc7enc writes those in mode 6 or, with an alpha of its own, mode 5."""
    bits = int.from_bytes(block, "little")
    if bits & 0x7f == 0x40:  # 7 bits and a shared low bit for each end, 4-bit weights
        ends = [(bits >> 7 + 7 * i) & 127 for i in range(8)]
        low = [(bits >> 63) & 1, (bits >> 64) & 1]
        weight = (0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64)[(bits >> 65) & 7]
        return tuple(((64 - weight) * (ends[2 * c] << 1 | low[0]) + weight * (ends[2 * c + 1] << 1 | low[1]) + 32 >> 6) / 255 for c in range(4))
    if bits & 0x3f == 0x20:  # 7 bits a colour, 8 bits alpha, 2-bit weights of their own; a rotation swaps alpha with a colour
        turn = (bits >> 6) & 3
        ends = [(bits >> 8 + 7 * i) & 127 for i in range(6)]
        a = [(bits >> 50) & 255, (bits >> 58) & 255]
        wc, wa = ((0, 21, 43, 64)[(bits >> at) & 1] for at in (66, 97))
        out = [(64 - wc) * (ends[2 * c] << 1 | ends[2 * c] >> 6) + wc * (ends[2 * c + 1] << 1 | ends[2 * c + 1] >> 6) + 32 >> 6 for c in range(3)]
        out.append((64 - wa) * a[0] + wa * a[1] + 32 >> 6)
        if turn:
            out[3], out[turn - 1] = out[turn - 1], out[3]
        return tuple(v / 255 for v in out)
    raise AssertionError(f"not a flat block of mode 5 or 6: {bits & 255:#x}")


def linear(v):
    """An sRGB value, 0..1, in linear light: what the graphics chip gives a shader from an sRGB texture."""
    return v / 12.92 if v <= 0.04045 else ((v + 0.055) / 1.055) ** 2.4


def strand_of(sample):
    """Which way the game's lighting takes the strand to lie, in (tangent, bitangent, normal), from a pixel of the direction map (docs/re/vfx.md 5.4)."""
    d = [2 * v - 1 for v in sample[:3]]
    n = math.sqrt(sum(v * v for v in d))
    return [v / n for v in d]


def coloured(albedo, flags, gradient):
    """The G-buffer shader's gradient step: with the flag and a gradient bound the colour is the gradient's at the albedo's red, whole."""
    return gradient(albedo[0]) if flags & checks.FLAG["EnableGradientMap"] and gradient else list(albedo)


def highlight(strand, strength, roughness, half):
    """The normal distribution of the game's lighting with a direction: narrow along the strand, wide across it. Vectors in (tangent, bitangent, normal)."""
    along = [strand[0], strand[1], 0.0]
    across = [strand[1], -strand[0], 0.0]
    a = roughness * roughness
    at, ab = max(a * (1 + strength), 0.04), max(a * (1 - strength), 0.04)
    dot = lambda p: sum(x * y for x, y in zip(p, half))
    return 1 / (math.pi * at * ab * ((dot(across) / at) ** 2 + (dot(along) / ab) ** 2 + half[2] ** 2) ** 2)


def bc5_flat(block):
    """What a flat BC5 block's endpoints say, R and G, 0..255."""
    return block[0], block[8]


class SharedCases(Base):
    def test_the_list_every_reader_is_held_to_says_what_the_start_serves(self):
        """schema/fixtures/material-readers.json. The other readers' own tests take its word, so it is held to the game's start here."""
        sys.path.append(str(REPO / "tools" / "kfc" / "tests"))
        from test_kfc import build_kfc
        from kfc.util import fnv1a32
        shared = json.loads((REPO / "schema/fixtures/material-readers.json").read_text(encoding="utf-8"))
        (self.tmp / "game").mkdir()
        build_kfc(self.tmp / "game", [(shared["gameMaterial"], fnv1a32(MATERIAL), 0, b"one material")], [b"unused"], chunk_size=4096)
        for i, case in enumerate(shared["cases"]):
            with self.subTest(case["say"]):
                m = Mod(self.tmp / str(i), shared["mod"], None, raw_doc="{}", files={f"blocks/{file}": text.encode() for file, text in case["files"].items()})
                if "b.json" not in case["files"]:
                    (m.dir / "blocks/b.json").unlink()
                want = {n: (s["id"] if s["id"] == shared["gameMaterial"] else guid_of(shared["mod"], s["id"]), s["effect"]) for n, s in case["serves"].items()}
                got = cook(m, extra=["--kfc", self.tmp / "game/test.kfc"], tmp=self.tmp, ok=(0, 1)).report  # 1: the shaders the cases name are not there
                self.assertEqual({r["name"]: (r["guid"], r.get("effect", "Pbr")) for r in got["materials"]}, want, got["errors"])


class Bytes(Base):
    def setUp(self):
        super().setUp()
        files = {"tex/a.png": checker(64, 64), "tex/n.png": checker(32, 16), "tex/e.png": checker(16, 16), "tex/big.png": checker(256, 256)}
        self.c = cook(MatMod(self.tmp, "m", {
            "plain": {"tint": "#ff0000"},
            "steel": {"kind": "metal", "albedo": "tex/big.png", "normal": "tex/n.png", "roughness": 0.3, "tint": "#bfe0ff"},
            "leaf": {"kind": "foliage", "albedo": "tex/a.png"},
            "rune": {"kind": "emissive", "albedo": "tex/a.png", "emissive": {"map": "tex/e.png", "color": "#7fd4ff", "strength": 8}},
        }, files=files), tmp=self.tmp)

    def test_round_trip_byte_identical(self):
        for r in self.c.resources_of(MATERIAL):
            raw = (self.c.out / r["file"]).read_bytes()
            self.assertEqual(ENC.encode(MATERIAL, DEC.decode(MATERIAL, raw)), raw, r["what"])

    def test_every_material_passes_the_rules(self):
        for name in blocks_in(self.c):
            self.assertEqual(checks.check_material(guid_of("m", name), decoded(self.c, "m", name), strict=True), [], name)

    def test_every_blob_a_material_names_is_served_under_its_real_hash(self):
        for name in blocks_in(self.c):
            for image in decoded(self.c, "m", name)["images"]:
                t = image["texture"]
                for ref in (t["content"], t["mipTailContent"]):
                    data = self.c.blob(ref["hash"])
                    h = ref["hash"]
                    self.assertEqual(tuple(content_hash(data)), (h["size"], h["hash0"], h["hash1"], h["hash2"]))

    def test_the_mip_tail_is_the_end_of_the_chain(self):
        t = decoded(self.c, "m", "steel")["images"][0]["texture"]
        self.assertEqual(t["width"], 256)
        chain, tail = self.c.blob(t["content"]["hash"]), self.c.blob(t["mipTailContent"]["hash"])
        self.assertEqual(chain[-len(tail):], tail)
        self.assertLess(len(tail), len(chain))

    def test_a_small_texture_has_no_ranges_and_one_blob(self):
        t = decoded(self.c, "m", "plain")["images"][0]["texture"]
        self.assertEqual((t["width"], t["height"], t["levelCount"]), (16, 16, 5))
        self.assertEqual(t["mipChainContentRanges"], [])
        self.assertEqual(t["content"]["hash"], t["mipTailContent"]["hash"])

    def test_same_input_same_bytes(self):
        again = cook(MatMod(self.tmp / "again", "m", {"plain": {"tint": "#ff0000"}}), tmp=self.tmp / "again")
        self.assertEqual(again.resource(guid_of("m", "plain"), MATERIAL), self.c.resource(guid_of("m", "plain"), MATERIAL))

    def test_the_manifest_lists_it_for_clients_only(self):
        entries = [e for e in self.c.manifest["entries"] if e["kind"] == "resource"]
        self.assertTrue(all(e["type"] == MATERIAL and e["side"] == "client" and e["mode"] == "new" for e in entries))
        self.assertEqual(len(entries), 4)

    def test_a_constant_map_is_shared_by_all_who_use_it(self):
        def hash_of(name, slot):
            return next(i["texture"]["content"]["hash"] for i in decoded(self.c, "m", name)["images"] if i["dataOffset"] == slot)
        self.assertEqual(hash_of("plain", checks.NORMAL), hash_of("rune", checks.NORMAL))
        # one streamed texture for them in the budget too
        hashes = {str(i["texture"]["content"]["hash"]) for n in blocks_in(self.c) for i in decoded(self.c, "m", n)["images"]}
        self.assertEqual(self.c.report["budget"]["streamedTextures"]["mods"], len(hashes))


class Kinds(Base):
    PIPELINES = {
        "opaque": ("Model_Visibility_GpuCulling2_Instanced", "Model_GBuffer_GpuCulling2_Instanced", "Model_Shadow_GpuCulling2_Instanced"),
        "metal": ("Model_Visibility_GpuCulling2_Instanced", "Model_GBuffer_GpuCulling2_Instanced", "Model_Shadow_GpuCulling2_Instanced"),
        "cutout": ("Model_Visibility_Discard_GpuCulling2_Instanced", "Model_GBuffer_GpuCulling2_Instanced", "Model_Shadow_Discard_GpuCulling2_Instanced"),
        "foliage": ("Model_Visibility_Discard_DoubleSided_GpuCulling2_Instanced", "Model_GBuffer_DoubleSided_GpuCulling2_Instanced", "Model_Shadow_Discard_DoubleSided_GpuCulling2_Instanced"),
        "cloth": ("Model_Visibility_DoubleSided_GpuCulling2_Instanced", "Model_GBuffer_DoubleSided_GpuCulling2_Instanced", "Model_Shadow_DoubleSided_GpuCulling2_Instanced"),
        "emissive": ("Model_Visibility_GpuCulling2_Instanced", "Model_GBuffer_GpuCulling2_Instanced", "Model_Shadow_GpuCulling2_Instanced"),
        "dithered": ("Model_Visibility_HashedAlpha_GpuCulling2_Instanced", "Model_GBuffer_GpuCulling2_Instanced", "Model_Shadow_HashedAlpha_GpuCulling2_Instanced"),
    }

    def test_each_kind_goes_to_its_pipelines(self):
        c = cook(MatMod(self.tmp, "m", {k: {"kind": k} for k in self.PIPELINES}), tmp=self.tmp)
        got = blocks_in(c)
        for kind, want in self.PIPELINES.items():
            self.assertEqual(tuple(got[kind]["pipelines"]), want, kind)
            self.assertEqual(checks.check_material(guid_of("m", kind), decoded(c, "m", kind), strict=True), [], kind)

    def test_kind_defaults_and_an_explicit_field_wins(self):
        c = cook(MatMod(self.tmp, "m", {"a": {"kind": "foliage"}, "b": {"kind": "foliage", "doubleSided": False, "alphaTest": False, "translucent": 0},
                                        "m": {"kind": "metal"}, "r": {"kind": "metal", "metallic": 0, "roughness": 1}}), tmp=self.tmp)
        self.assertEqual(sorted(decoded(c, "m", "a")["flags"]), ["AlphaTested", "DoubleSided", "Foliage", "Translucent"])
        self.assertEqual(decoded(c, "m", "b")["flags"], ["Foliage"])

        def params(name):
            v = decoded(c, "m", name)
            t = next(i["texture"] for i in v["images"] if i["dataOffset"] == checks.PARAMS)
            return bc1_endpoints(c.blob(t["content"]["hash"])[:8])[0]
        self.assertAlmostEqual(params("m")[0], 1.0, 1)
        self.assertAlmostEqual(params("m")[1], 0.35, 1)
        self.assertAlmostEqual(params("r")[0], 0.0, 1)
        self.assertAlmostEqual(params("r")[1], 1.0, 1)

    def test_transparent_without_its_shader_says_where_it_comes_from(self):
        c = cook(MatMod(self.tmp, "m", {"glass": {"kind": "transparent"}}), tmp=self.tmp, ok=(1,))
        self.assertIn("m: blocks/b.json: materials.glass.shader: a transparent material needs one", c.report["errors"][0])
        self.assertEqual(c.report["materials"], [])


def grid_words(v):
    d = bytes(v["data"]) if isinstance(v["data"], list) else bytes.fromhex(v["data"]["bytes"])
    return list(struct.unpack("<10I", d)), list(struct.unpack("<10f", d))


def tag_of(words):
    """The tag grid_block writes: the low 8 bits of axisSize, then of lineSize."""
    return (words[0] & 0xff) | (words[1] & 0xff) << 8


class Transparent(Base):
    """kind "transparent": a GridRfxRenderMaterial on effect Grid, the pair the game sends to its transparent pass (docs/re/shaders.md 2)."""

    def glass(self, mods=None, extra=(), ok=(0,), folder=None):
        folder = folder or self.tmp
        mods = mods or {"m": {"glass": {"kind": "transparent", "tint": "#ffffff", "shader": "fx/glass.spv", "shaderConstants": [1.5, -2]}}}
        return cook(*[MatMod(folder, mod, blocks, files={"fx/glass.spv": SPV}) for mod, blocks in mods.items()], extra=extra, ok=ok, tmp=folder)

    def test_it_is_a_grid_record_with_no_flags_and_no_textures(self):
        c = self.glass()
        v = decoded(c, "m", "glass")
        self.assertEqual(v["effectId"], "Grid")
        self.assertEqual(v["flags"], [])
        self.assertEqual(v["dataTypeSignature"]["value"], 0x81ea927a)
        self.assertEqual((v["images"], v["textureFeedbacks"]), ([], []))
        words, floats = grid_words(v)
        self.assertTrue(all(math.isfinite(x) for x in floats))
        # the stock pattern's sizes with the tag in their low bits; white at half and three quarters, premultiplied
        self.assertAlmostEqual(floats[0], 0.5, places=4)
        self.assertAlmostEqual(floats[1], 0.9, places=4)
        self.assertEqual(floats[2:6], [0.5, 0.5, 0.5, 0.5])
        self.assertEqual(floats[6:10], [0.75, 0.75, 0.75, 0.75])
        self.assertEqual(c.resources_of("keen::RenderTextureResource"), [])

    def test_the_report_names_its_pass_tag_and_hook(self):
        c = self.glass()
        m = blocks_in(c)["glass"]
        self.assertEqual(m["pipelines"], [GRID_PIPELINE])
        self.assertEqual((m["effect"], m["tag"], m["shader"], m["shaderConstants"]), ("Grid", 1, "fx/glass.spv", [1.5, -2]))
        self.assertEqual((m["renderFlags"], m["blockFlags"], m["textures"]), (0, 0, 0))
        words, _ = grid_words(decoded(c, "m", "glass"))
        self.assertEqual(m["record"], words)
        self.assertEqual(tag_of(words), 1)

    def test_every_material_its_own_tag_in_load_order(self):
        blocks = lambda *names: {n: {"kind": "transparent", "tint": "#336699", "shader": "fx/glass.spv"} for n in names}
        c = self.glass({"a": blocks("one", "two"), "b": blocks("one", "three")})
        got = {(m["mod"], m["name"]): m for m in c.report["materials"]}
        self.assertEqual([got[k]["tag"] for k in (("a", "one"), ("a", "two"), ("b", "one"), ("b", "three"))], [1, 2, 3, 4])
        # each record names its own: the same block in two mods is two materials, two GUIDs, two records
        self.assertEqual(len({m["guid"] for m in got.values()}), 4)
        self.assertEqual(len({tuple(m["record"]) for m in got.values()}), 4)
        for (mod, name), m in got.items():
            self.assertEqual(tag_of(grid_words(decoded(c, mod, name))[0]), m["tag"], (mod, name))

    def test_any_tint_gives_a_record_the_stock_pattern_draws(self):
        for tint in ("#000000", "#ff0000", "#7fd4ff", "#fff"):
            with self.subTest(tint):
                folder = self.tmp / tint.strip("#")
                c = self.glass({"m": {"glass": {"kind": "transparent", "tint": tint, "shader": "fx/glass.spv"}}}, folder=folder)
                _, floats = grid_words(decoded(c, "m", "glass"))
                self.assertTrue(all(math.isfinite(x) and x >= 0 for x in floats), floats)
                self.assertEqual((floats[5], floats[9]), (0.5, 0.75))  # the alphas: above the stock shader's 0.01 cut
                for k in range(3):
                    self.assertLessEqual(floats[2 + k], floats[5])

    def test_it_counts_on_the_grid_pool_not_the_pbr_materials_or_textures(self):
        c = self.glass()
        b = c.report["budget"]
        self.assertEqual(b["gridMaterials"], {"game": 0, "mods": 1, "capacity": 128, "roomKnown": False})
        self.assertEqual((b["materials"]["mods"], b["streamedTextures"]["mods"]), (0, 0))

    def test_the_last_grid_record_fits_and_over_128_warns_and_admits(self):
        c = self.glass(extra=("--counts", "gridMaterials=127"), folder=self.tmp / "ok")
        self.assertEqual(c.report["budget"]["gridMaterials"]["mods"], 1)
        self.assertFalse(any("128" in w for w in c.report["warnings"]), c.report["warnings"])
        c = self.glass(extra=("--counts", "gridMaterials=128"), folder=self.tmp / "over")
        self.assertEqual(c.report["refusedMods"], [])
        self.assertEqual(len(c.report["materials"]), 1)
        self.assertTrue(any("128" in w for w in c.report["warnings"]), c.report["warnings"])

    def test_the_budget_command_says_the_room_is_not_known(self):
        b = json.loads(run("budget").stdout)
        self.assertEqual(b["gridMaterials"], {"game": 0, "capacity": 128, "room": 128, "roomKnown": False})

    def test_it_is_served_to_clients_as_a_new_resource(self):
        c = self.glass()
        entries = [e for e in c.manifest["entries"] if e["kind"] == "resource"]
        self.assertEqual([(e["type"], e["side"], e["mode"]) for e in entries], [(MATERIAL, "client", "new")])

    def test_what_it_builds_it_reads_back(self):
        c = self.glass()
        f = self.tmp / "records.bin"
        raw = c.resource(guid_of("m", "glass"), MATERIAL)
        f.write_bytes(struct.pack("<I", len(raw)) + raw)
        got = json.loads(run("material-roundtrip", f).stdout)
        self.assertEqual((got["records"], got["identical"]), (1, 1))
        self.assertEqual(ENC.encode(MATERIAL, DEC.decode(MATERIAL, raw)), raw)

    def test_same_input_same_bytes(self):
        a = self.glass(folder=self.tmp / "a")
        b = self.glass(folder=self.tmp / "b")
        self.assertEqual(a.resource(guid_of("m", "glass"), MATERIAL), b.resource(guid_of("m", "glass"), MATERIAL))

    def test_next_to_pbr_materials_each_keeps_its_own(self):
        c = cook(MatMod(self.tmp, "m", {"steel": {"kind": "metal"}, "glass": {"kind": "transparent", "shader": "g.spv"}}, files={"g.spv": SPV}), tmp=self.tmp)
        got = blocks_in(c)
        self.assertEqual(got["glass"]["pipelines"], [GRID_PIPELINE])
        self.assertEqual(tuple(got["steel"]["pipelines"]), Kinds.PIPELINES["metal"])
        self.assertNotIn("effect", got["steel"])
        self.assertEqual(c.report["budget"]["materials"]["mods"], 1)
        self.assertEqual(c.report["budget"]["gridMaterials"]["mods"], 1)
        self.assertEqual(decoded(c, "m", "steel")["effectId"], "Pbr")

    def test_mistakes(self):
        runs = 0
        for block, want, files in (
            ({"kind": "transparent", "shader": "g.png"}, "materials.x.shader: expected the path of a compiled .spv", None),
            ({"kind": "transparent", "shader": 3}, "materials.x.shader: expected the path of a compiled .spv", None),
            ({"kind": "transparent", "shader": "g.spv", "tint": "##369"}, "materials.x.tint: expected a colour", None),
            ({"kind": "transparent", "shader": "g.spv", "was": ""}, "materials.x.was: expected the block's old name", None),
            ({"kind": "transparent", "shader": "g.spv", "albedo": "a.png"}, "materials.x.albedo: a transparent material draws with its own shader", {"g.spv": SPV}),
            ({"kind": "transparent", "shader": "g.spv", "roughness": 0.5}, "materials.x.roughness: a transparent material draws with its own shader", {"g.spv": SPV}),
            ({"kind": "transparent", "shader": "g.spv", "replaces": "c0ffee00-0000-0000-0000-000000000000"}, "materials.x.replaces: a transparent material can't replace",
             {"g.spv": SPV}),
            ({"kind": "transparent", "shader": "g.spv", "shaderConstants": [0] * 17}, "materials.x.shaderConstants: 17 numbers", {"g.spv": SPV}),
            ({"kind": "transparent", "shader": "g.spv", "shaderConstants": 1}, "materials.x.shaderConstants: expected an array", {"g.spv": SPV}),
            ({"kind": "transparent", "shader": "g.spv", "shaderConstants": ["a"]}, "materials.x.shaderConstants[0]", {"g.spv": SPV}),
            ({"kind": "transparent", "shader": "g.spv", "shaderConstants": [1e39]}, "materials.x.shaderConstants[0]", {"g.spv": SPV}),
        ):
            runs += 1
            with self.subTest(want=want, block=block):
                folder = self.tmp / f"bad{runs}"
                c = cook(MatMod(folder, "m", {"x": block}, files=files), tmp=folder, ok=(1,))
                self.assertTrue(any(want in e for e in c.report["errors"]), c.report["errors"])
                self.assertEqual(c.report["materials"], [])

    def test_shader_constants_above_1e30_warn_and_cook(self):
        c = self.glass({"m": {"glass": {"kind": "transparent", "shader": "fx/glass.spv", "shaderConstants": [2e30, -1e35]}}})
        self.assertEqual(c.report["errors"], [])
        self.assertEqual(list(blocks_in(c)), ["glass"])
        self.assertTrue(any("1e30" in w for w in c.report["warnings"]), c.report["warnings"])

    def test_a_shader_file_it_cant_use_draws_the_tinted_grid_and_warns(self):
        # The owner's choice (2026-12-20): a missing, unreadable, outside or non-SPIR-V shader file is no refusal. The material is served with the
        # game's grid in its tint, and the warning says why; a path outside the mod's folder is never read.
        runs = 0
        for shader, want, files in (
            ("no.spv", "materials.x.shader: no.spv: can't read it", None),
            ("../up.spv", "materials.x.shader: ../up.spv: must be relative, inside the mod's folder (not read)", None),
            ("g.spv", "materials.x.shader: g.spv: not SPIR-V", {"g.spv": struct.pack(">5I", 0x07230203, 0x00010500, 0, 1, 0)}),
            ("g.spv", "materials.x.shader: g.spv: not SPIR-V", {"g.spv": SPV[:16]}),
        ):
            runs += 1
            with self.subTest(want=want):
                folder = self.tmp / f"fall{runs}"
                c = cook(MatMod(folder, "m", {"x": {"kind": "transparent", "tint": "#336699", "shader": shader}}, files=files), tmp=folder)
                self.assertEqual(c.report["errors"], [])
                self.assertTrue(any(want in w and "draws the game's grid in its tint instead" in w for w in c.report["warnings"]), c.report["warnings"])
                m = blocks_in(c)["x"]
                self.assertEqual((m["effect"], m["hook"]), ("Grid", False))
                self.assertNotIn("surfaceModule", c.report)

    def test_a_particle_cant_take_a_transparent_material(self):
        c = cook(MatMod(self.tmp, "m", {"glass": {"kind": "transparent", "shader": "g.spv"}}, vfx={"fx": {"particles": [{"burst": 1, "material": "glass"}]}},
                        files={"g.spv": SPV}), tmp=self.tmp, ok=(1,))
        self.assertTrue(any("vfx.fx.particles[0].material: \"glass\" is a transparent surface" in e for e in c.report["errors"]), c.report["errors"])
        self.assertEqual(c.report["blocks"], [])
        self.assertEqual(list(blocks_in(c)), ["glass"])  # the material itself still builds


class Fields(Base):
    def test_the_block(self):
        c = cook(MatMod(self.tmp, "m", {"x": {"uvScale": [2, 3], "reflectance": 0.25, "translucent": 0.5, "vertexColor": True, "shadows": False, "frost": False, "snow": False, "wetness": False,
                                              "contactShadows": False, "doubleSided": True, "emissive": {"color": "#ffffff", "strength": 8, "exposure": 0.5},
                                              "dissolve": {"color": "#ff0000", "width": 0.1, "noiseTiling": 2, "noiseBlend": 0.25}}}), tmp=self.tmp)
        v = decoded(c, "m", "x")
        d, f, u = block_fields(v)
        self.assertEqual(len(d), 244)
        self.assertEqual(v["dataTypeSignature"]["value"], 0x1220f31f)
        self.assertEqual(v["effectId"], "Pbr")
        self.assertEqual((f(0x3c), f(0x40)), (2, 3))
        self.assertAlmostEqual(f(0x5c), 0.25)
        self.assertEqual(f(0x8c), 1)
        self.assertEqual((u(0x94), u(0x98), u(0x9c)), (255, 0, 255))
        self.assertEqual(f(0xa0), 0.5)
        self.assertEqual((f(0xa8), f(0xac)), (8, 0.5))
        self.assertEqual((f(0xd0), f(0xd4), f(0xd8)), (1, 0, 0))
        self.assertAlmostEqual(f(0xdc), 10, 4)
        self.assertEqual(f(0xe0), 1)
        self.assertEqual(u(0xe4), 2)
        self.assertEqual((f(0xe8), f(0xec)), (2, 0.25))
        flags = u(0xf0)
        for name in ("EnableDissolve", "FlipBackfaceNormals", "DisableFrostShader", "DisableSnowShader", "DisableWetnessShader", "FoliageTranslucency"):
            self.assertTrue(flags & checks.FLAG[name], name)
        for name in ("EnableContactShadows", "SampleOpacity", "EnableHashedAlpha"):
            self.assertFalse(flags & checks.FLAG[name], name)
        self.assertEqual(sorted(v["flags"]), ["CanDissolve", "DisableShadows", "DoubleSided", "Foliage", "Translucent"])

    def test_defaults_are_the_games_usual_values(self):
        c = cook(MatMod(self.tmp, "m", {"x": {}}), tmp=self.tmp)
        v = decoded(c, "m", "x")
        d, f, u = block_fields(v)
        self.assertEqual((f(0x3c), f(0x40), f(0x44), f(0x48)), (1, 1, 0, 0))
        self.assertAlmostEqual(f(0x5c), 0.5028854608535767)
        self.assertEqual((u(0x94), u(0x98), u(0x9c)), (255, 255, 255))
        self.assertEqual((f(0xa8), f(0xac)), (1, 0.75))
        self.assertEqual(u(0xf0), checks.FLAG["EnableContactShadows"])
        self.assertEqual(v["flags"], ["Foliage"])
        self.assertEqual([i["dataOffset"] for i in v["images"]], [checks.ALBEDO, checks.NORMAL, checks.PARAMS])
        self.assertEqual(v["textureFeedbacks"], [{"dataOffset": 0x64, "renderMaterialImageIndices": [0, 1, 2]}])

    def test_the_formats_are_the_games(self):
        c = cook(MatMod(self.tmp, "m", {"x": {"emissive": "#ffffff"}}), tmp=self.tmp)
        got = {i["dataOffset"]: i["texture"]["format"] for i in decoded(c, "m", "x")["images"]}
        self.assertEqual(got[checks.ALBEDO], "BC7_srgb_block")
        self.assertEqual(got[checks.NORMAL], "BC5_unorm_block")
        self.assertEqual(got[checks.PARAMS], "BC1_RGB_unorm_block")
        self.assertEqual(got[checks.EMISSIVE], "BC7_srgb_block")
        self.assertEqual([i["dataOffset"] for i in decoded(c, "m", "x")["images"]][0], checks.EMISSIVE)

    def test_a_flat_normal_is_flat(self):
        c = cook(MatMod(self.tmp, "m", {"x": {}}), tmp=self.tmp)
        t = next(i["texture"] for i in decoded(c, "m", "x")["images"] if i["dataOffset"] == checks.NORMAL)
        r, g = bc5_flat(c.blob(t["content"]["hash"]))
        self.assertAlmostEqual(r, 128, delta=1)
        self.assertAlmostEqual(g, 128, delta=1)

    def test_reflectance_from_params_takes_a_format_with_alpha(self):
        c = cook(MatMod(self.tmp, "m", {"x": {"params": "p.png", "reflectance": "params"}}, files={"p.png": png(8, 8)}), tmp=self.tmp)
        v = decoded(c, "m", "x")
        _, f, u = block_fields(v)
        self.assertEqual(f(0x5c), -1)
        self.assertTrue(u(0xf0) & checks.FLAG["SampleAo"])
        self.assertEqual(next(i["texture"]["format"] for i in v["images"] if i["dataOffset"] == checks.PARAMS), "BC7_unorm_block")

    def test_gltf_channels_become_the_games(self):
        def solid(r, g, b):
            return png(4, 4, (r, g, b, 255))
        c = cook(MatMod(self.tmp, "m", {"x": {"metallicRoughness": "mr.png", "occlusion": "ao.png", "roughness": 0.5}},
                        files={"mr.png": solid(10, 200, 240), "ao.png": solid(120, 0, 0)}), tmp=self.tmp)
        v = decoded(c, "m", "x")
        t = next(i["texture"] for i in v["images"] if i["dataOffset"] == checks.PARAMS)
        r, g, b = bc1_endpoints(c.blob(t["content"]["hash"])[:8])[0]
        self.assertAlmostEqual(r, 240 / 255, delta=0.05)      # metallic: B
        self.assertAlmostEqual(g, 100 / 255, delta=0.05)      # roughness: G, by the factor
        self.assertAlmostEqual(b, 120 / 255, delta=0.05)      # occlusion: R of its own map
        self.assertTrue(block_fields(v)[2](0xf0) & checks.FLAG["SampleAo"])

    def test_maps_of_two_sizes_are_brought_to_the_larger(self):
        c = cook(MatMod(self.tmp, "m", {"x": {"metallicRoughness": "mr.png", "occlusion": "ao.png"}}, files={"mr.png": png(64, 64), "ao.png": png(16, 16)}), tmp=self.tmp)
        t = next(i["texture"] for i in decoded(c, "m", "x")["images"] if i["dataOffset"] == checks.PARAMS)
        self.assertEqual((t["width"], t["height"]), (64, 64))

    def test_a_guid_follows_the_block_rule_and_was_keeps_it(self):
        c = cook(MatMod(self.tmp, "m", {"new_name": {"was": "old_name"}}), tmp=self.tmp)
        self.assertEqual(blocks_in(c)["new_name"]["guid"], guid_of("m", "old_name"))
        self.assertEqual(run("id", "m", "material", "old_name").stdout.strip(), guid_of("m", "old_name"))


class TintMask(Base):
    """tintMask: one PNG whose R, G and B say where the instance's colours 0, 1 and 2 land (skin, eyebrow and eye colour; an item's dyes)."""
    TINT = (0x70, 0x74, 0x78)
    MAPS = [checks.ALBEDO, checks.NORMAL, checks.PARAMS]

    def one(self, block, files=None, folder="x", **kw):
        return cook(MatMod(self.tmp / folder, "m", {"x": block}, files=files), tmp=self.tmp / folder, **kw)

    def masks(self, c, name="x", mod="m"):
        """Its bits, its image slots and feedback list, and the decoded masks by colour."""
        v = decoded(c, mod, name)
        self.assertEqual(checks.check_material(guid_of(mod, name), v, strict=True), [])
        got = {}
        for i in v["images"]:
            if i["dataOffset"] in self.TINT:
                t = i["texture"]
                self.assertEqual(t["format"], "BC4_unorm_block")
                got[self.TINT.index(i["dataOffset"])] = bc4_pixels(c.blob(t["content"]["hash"]), t["width"], t["height"])
        return block_fields(v)[2](0x6c), [i["dataOffset"] for i in v["images"]], v["textureFeedbacks"], got

    def test_the_channels_that_are_painted_and_no_others(self):
        for i, used in enumerate(((0,), (1,), (2,), (0, 1), (1, 2), (0, 2), (0, 1, 2))):
            with self.subTest(used):
                # each channel in a quarter of its own, so that no two are the same
                c = self.one({"tintMask": "m.png"}, {"m.png": painted(16, 16, lambda x, y: tuple(255 if k in used and x // 4 == k else 0 for k in range(3)) + (255,))}, f"c{i}")
                bits, slots, feedback, got = self.masks(c)
                self.assertEqual(bits, sum(1 << k for k in used))
                self.assertEqual(slots, self.MAPS + [self.TINT[k] for k in used])
                self.assertEqual(feedback, [{"dataOffset": 0x64, "renderMaterialImageIndices": list(range(3 + len(used)))}])
                for k in used:
                    self.assertEqual([[p for p in row] for row in got[k]], [[1.0 if x // 4 == k else 0.0 for x in range(16)] for _ in range(16)])
                m = blocks_in(c)["x"]
                self.assertEqual((m["textures"], m["tintChannels"]), (3 + len(used), list(used)))
                self.assertEqual(c.report["budget"]["streamedTextures"]["mods"], 3 + len(used))
                self.assertEqual(c.report["warnings"], [])

    def test_only_the_tint_fields_differ_from_the_block_without_one(self):
        plain = decoded(self.one({"kind": "cloth", "tint": "#e0d0c0"}, folder="plain"), "m", "x")
        masked = decoded(self.one({"kind": "cloth", "tint": "#e0d0c0", "tintMask": "m.png"}, {"m.png": painted(16, 16, lambda x, y: (x * 16, 255 - x * 16, y * 16, 255))}, "masked"), "m", "x")
        a, b = block_fields(plain)[0], block_fields(masked)[0]
        self.assertEqual((a[:0x6c], a[0x70:]), (b[:0x6c], b[0x70:]))
        self.assertEqual((a[0x6c:0x70], b[0x6c:0x70]), (bytes(4), bytes((7, 0, 0, 0))))
        self.assertEqual(plain["images"], masked["images"][:3])
        self.assertEqual((plain["flags"], plain["dataTypeSignature"]), (masked["flags"], masked["dataTypeSignature"]))

    def test_the_masks_come_after_every_other_map(self):
        c = self.one({"emissive": "#ff0000", "tintMask": "m.png"}, {"m.png": painted(16, 16, lambda x, y: (x * 16, 255 - x * 16, y * 16, 255))})
        bits, slots, feedback, _ = self.masks(c)
        self.assertEqual((bits, slots), (7, [checks.EMISSIVE] + self.MAPS + list(self.TINT)))
        self.assertEqual(feedback[0]["renderMaterialImageIndices"], list(range(7)))  # the loader takes eight

    def test_a_grey_png_is_a_mask_for_colour_0(self):
        ramp = painted(16, 16, lambda x, y: (x * 17, x * 17, x * 17, 255))
        for i, data in enumerate((ramp, png(16, 16, (200,), 0))):  # RGBA with three equal channels; a PNG with one channel
            with self.subTest(i):
                bits, slots, _, got = self.masks(self.one({"tintMask": "m.png"}, {"m.png": data}, f"g{i}"))
                self.assertEqual((bits, slots), (1, self.MAPS + [0x70]))
                for x in range(16):
                    self.assertAlmostEqual(got[0][0][x], (x * 17 if i == 0 else 200) / 255, delta=2.5 / 255)

    def test_what_is_see_through_is_not_painted(self):
        # green lies under the see-through half: an image program keeps colour there
        c = self.one({"tintMask": "m.png"}, {"m.png": painted(16, 16, lambda x, y: (255, 0, 0, 255) if x < 4 else (255, 0, 0, 128) if x < 8 else (255, 255, 0, 0))})
        bits, _, _, got = self.masks(c)
        self.assertEqual(bits, 1)
        self.assertEqual([round(v * 255) for v in got[0][0]], [255] * 4 + [128] * 4 + [0] * 8)

    def test_a_grey_png_with_colour_under_the_see_through_part_stays_grey(self):
        c = self.one({"tintMask": "m.png"}, {"m.png": painted(16, 16, lambda x, y: (255, 255, 255, 255) if x < 8 else (0, 200, 90, 0))})
        self.assertEqual(self.masks(c)[0], 1)

    def test_nothing_painted_is_the_material_without_a_mask_and_a_warning(self):
        plain = self.one({"tint": "#c0a090"}, folder="plain").resource(guid_of("m", "x"), MATERIAL)
        for i, data in enumerate((png(16, 16, (0, 0, 0, 255)), png(16, 16, (255, 0, 0, 0)))):
            c = self.one({"tint": "#c0a090", "tintMask": "m.png"}, {"m.png": data}, f"n{i}")
            self.assertEqual(c.resource(guid_of("m", "x"), MATERIAL), plain)
            self.assertNotIn("tintChannels", blocks_in(c)["x"])
            self.assertEqual(c.report["budget"]["streamedTextures"]["mods"], 3)
            self.assertEqual(len([w for w in c.report["warnings"] if "materials.x.tintMask: m.png has nothing painted" in w]), 1, c.report["warnings"])

    def test_the_mask_may_have_its_own_size(self):
        c = self.one({"albedo": "a.png", "tintMask": "m.png"}, {"a.png": checker(256, 256), "m.png": painted(32, 64, lambda x, y: (y * 4, 0, 0, 255))})
        self.assertEqual({i["dataOffset"]: (i["texture"]["width"], i["texture"]["height"]) for i in decoded(c, "m", "x")["images"] if i["dataOffset"] in (0x14, 0x70)},
                         {0x14: (256, 256), 0x70: (32, 64)})
        self.assertEqual(self.masks(c)[0], 1)

    def test_every_blob_and_the_mip_tail(self):
        c = self.one({"tintMask": "m.png"}, {"m.png": painted(256, 256, lambda x, y: (x, y, 0, 255))})
        for i in decoded(c, "m", "x")["images"]:
            chain, tail = (c.blob(i["texture"][k]["hash"]) for k in ("content", "mipTailContent"))
            self.assertEqual(chain[-len(tail):], tail)
        # the smallest level is the mean of the largest: a mask is numbers, not a colour with a curve
        chain = c.blob(next(i["texture"] for i in decoded(c, "m", "x")["images"] if i["dataOffset"] == 0x70)["content"]["hash"])
        self.assertAlmostEqual(chain[-8], 127.5, delta=2)

    def test_a_colour_lands_on_a_painted_pixel_as_the_shader_says(self):
        # brow painted over skin at the top, an eye with nothing but its own colour at the bottom, bare metal at the right
        def paint(x, y):
            if x >= 24:
                return (0, 0, 0, 255)
            return (96, 159, 0, 255) if y < 8 else (0, 0, 255, 255) if y >= 24 else (255, 0, 0, 255)
        _, _, _, got = self.masks(self.one({"tintMask": "m.png"}, {"m.png": painted(32, 32, paint)}))
        albedo = (0.85, 0.8, 0.78)
        for skin, brow, eye in (((255, 255, 255),) * 3, ((226, 178, 150), (60, 40, 30), (70, 130, 190)), ((92, 58, 44), (20, 16, 14), (110, 80, 40))):
            for x, y in ((4, 4), (4, 16), (4, 28), (28, 16)):
                with self.subTest(skin=skin, x=x, y=y):
                    here = tinted(albedo, (skin, brow, eye), {k: m[y][x] for k, m in got.items()})
                    meant = tinted(albedo, (skin, brow, eye), {k: paint(x, y)[k] / 255 for k in range(3)})
                    for a, b in zip(here, meant):
                        self.assertAlmostEqual(a, b, delta=2 / 255)
        self.assertEqual(tinted(albedo, ((92, 58, 44),) * 3, {k: m[16][28] for k, m in got.items()}), list(albedo))
        for a, b in zip(tinted(albedo, ((92, 58, 44), (0, 0, 0), (0, 0, 0)), {k: m[16][4] for k, m in got.items()}), (0.85 * 92 / 255, 0.8 * 58 / 255, 0.78 * 44 / 255)):
            self.assertAlmostEqual(a, b, places=5)

    def test_the_record_other_readers_are_held_to(self):
        shared = json.loads((REPO / "schema/fixtures/material-tint-mask.json").read_text(encoding="utf-8"))
        mask = painted(16, 16, lambda x, y: (255 if x < 8 else 0, 0, 255 if y >= 8 else 0, 255))
        c = cook(MatMod(self.tmp, "m", {"skin": shared["block"]}, files={"mask.png": mask}), tmp=self.tmp)
        self.assertEqual(blocks_in(c)["skin"]["tintChannels"], shared["channels"])
        self.assertEqual(c.resource(guid_of("m", "skin"), MATERIAL).hex(), shared["record"])

    def test_the_pages_example_cooks(self):
        page = (REPO / "docs/kiln/modding/materials.md").read_text(encoding="utf-8").split("## Skin and dyes")[1].split("```jsonc\n")[1].split("```")[0]
        blocks = json.loads(page)["materials"]
        files = {f: png(16, 16) for b in blocks.values() for f in b.values() if str(f).endswith(".png")}
        for f in files:
            if "mask" in f:
                files[f] = painted(16, 16, lambda x, y: (x * 16, 255 - x * 16, 0, 255))
        c = cook(MatMod(self.tmp, "m", blocks, files=files), tmp=self.tmp)
        self.assertEqual(c.report["warnings"], [])
        for name in blocks:
            self.assertEqual(self.masks(c, name)[0], 3, name)

    def test_every_kind_on_the_pbr_shaders_takes_one(self):
        mask = painted(16, 16, lambda x, y: (x * 16, 0, 0, 255))
        c = cook(MatMod(self.tmp, "m", {k: {"kind": k, "tintMask": "m.png"} for k in Kinds.PIPELINES}, files={"m.png": mask}), tmp=self.tmp)
        for kind, pipelines in Kinds.PIPELINES.items():
            self.assertEqual(self.masks(c, kind)[0], 1, kind)
            self.assertEqual(tuple(blocks_in(c)[kind]["pipelines"]), pipelines)

    def test_two_mods_with_one_mask_share_its_texture(self):
        mask = painted(64, 64, lambda x, y: (x * 4, 0, y * 4, 255))
        c = cook(*[MatMod(self.tmp, mod, {"x": {"tintMask": "m.png"}}, files={"m.png": mask}) for mod in ("a", "b")], tmp=self.tmp)
        self.assertEqual([self.masks(c, mod=mod)[0] for mod in ("a", "b")], [5, 5])
        self.assertEqual((c.report["budget"]["materials"]["mods"], c.report["budget"]["streamedTextures"]["mods"]), (2, 5))

    def test_one_in_place_of_a_game_material(self):
        guid = "c0ffee00-0000-0000-0000-000000000000"
        sys.path.append(str(REPO / "tools" / "kfc" / "tests"))
        from test_kfc import build_kfc
        from kfc.util import fnv1a32
        (self.tmp / "game").mkdir()
        build_kfc(self.tmp / "game", [(guid, fnv1a32(MATERIAL), 0, b"one material")], [b"unused"], chunk_size=4096)
        c = self.one({"replaces": guid, "tintMask": "m.png"}, {"m.png": painted(16, 16, lambda x, y: (x * 16, 0, 0, 255))}, extra=["--kfc", self.tmp / "game/test.kfc"])
        self.assertEqual(block_fields(c.decoded(guid, MATERIAL))[2](0x6c), 1)

    def test_mistakes(self):
        spv = {"g.spv": SPV, "m.png": png(8, 8)}
        for i, (block, want, files) in enumerate((
            ({"tintMask": 3}, "materials.x.tintMask: expected a path", None),
            ({"tintMask": {"map": "m.png"}}, "materials.x.tintMask: expected a path", None),
            ({"tintMask": "m.jpg"}, "materials.x.tintMask", None),
            ({"tintMask": "no.png"}, "materials.x.tintMask: no.png: can't read it", None),
            ({"tintMask": "../up.png"}, "materials.x.tintMask: ../up.png: must be relative", None),
            ({"tintMask": "m.png"}, "materials.x.tintMask: m.png: 12x16 is not a power of two", {"m.png": png(12, 16)}),
            ({"kind": "transparent", "shader": "g.spv", "tintMask": "m.png"}, "materials.x.tintMask: a transparent material draws with its own shader", spv),
        )):
            with self.subTest(want):
                c = self.one(block, files, f"bad{i}", ok=(1,))
                self.assertTrue(any(want in e for e in c.report["errors"]), c.report["errors"])
                self.assertEqual(c.report["materials"], [])

    def test_the_last_mask_that_fits_and_the_next(self):
        files = {"m.png": painted(16, 16, lambda x, y: (x * 16, 255 - x * 16, y * 16, 255))}
        c = self.one({"tintMask": "m.png"}, files, "fits", extra=("--counts", "streamedTextures=16377"))
        self.assertEqual(c.report["budget"]["streamedTextures"]["mods"], 6)
        c = self.one({"tintMask": "m.png"}, files, "over", extra=("--counts", "streamedTextures=16378"), ok=(1,))
        self.assertIn("streamed textures: needs 6, 5 left", c.report["refusedMods"][0])

    def test_a_material_without_one_is_what_it_was(self):
        # every file the cook wrote for these blocks before it knew tintMask (Kiln 1.0, 574c3898138), by name and content
        files = {"tex/a.png": checker(64, 64), "tex/n.png": checker(32, 16), "tex/e.png": checker(16, 16)}
        c = cook(MatMod(self.tmp, "m", {
            "plain": {"tint": "#ff0000"},
            "steel": {"kind": "metal", "albedo": "tex/a.png", "normal": "tex/n.png", "roughness": 0.3, "tint": "#bfe0ff"},
            "leaf": {"kind": "foliage", "albedo": "tex/a.png", "dissolve": True},
            "rune": {"kind": "emissive", "albedo": "tex/a.png", "occlusion": "tex/e.png", "emissive": {"map": "tex/e.png", "color": "#7fd4ff", "strength": 8}},
        }, files=files), tmp=self.tmp)
        import hashlib
        h = hashlib.sha256()
        for name in sorted(blocks_in(c)):
            h.update(c.resource(guid_of("m", name), MATERIAL))
            for i in decoded(c, "m", name)["images"]:
                h.update(c.blob(i["texture"]["content"]["hash"]) + c.blob(i["texture"]["mipTailContent"]["hash"]))
        self.assertEqual(h.hexdigest(), "4a82d367e876df98a2c9916aa7c4659b7998d31a82b6f10a814d4e6247c3b7a4")


class Hair(Base):
    """gradient, anisotropy, vertexAlpha, flipBackNormals and height: what a mod's own hair needs that the game's hair materials have."""
    MAPS = [checks.ALBEDO, checks.NORMAL, checks.PARAMS]

    def one(self, block, files=None, folder="x", **kw):
        cache = self.tmp / folder / "cache"
        c = cook(MatMod(self.tmp / folder, "m", {"x": block}, files=files), tmp=self.tmp / folder, extra=("--cache", cache, *kw.pop("extra", ())), **kw)
        c.cache = cache
        return c

    def record(self, c, name="x"):
        v = decoded(c, "m", name)
        self.assertEqual(checks.check_material(guid_of("m", name), v, strict=True), [])
        return v

    def image(self, v, slot):
        return next(i["texture"] for i in v["images"] if i["dataOffset"] == slot)

    def flat(self, c, slot, block=0):
        """The colour of one 4x4 block of a map's first level."""
        return bc7_flat(c.blob(self.image(self.record(c), slot)["content"]["hash"])[block * 16:][:16])

    def direction(self, block, files=None, folder="x"):
        """Every pixel of the direction map as it went to the encoder: what a solid PNG gives. Read from the file, a flat block."""
        c = self.one(block, files, folder)
        got = self.flat(c, checks.ANISOTROPY)
        self.assertEqual(c.report["warnings"], [])
        return strand_of(got), got[3]

    def test_each_field_changes_its_own_bytes_and_nothing_else(self):
        base = {"kind": "dithered", "doubleSided": True, "tint": "#c8c8c8"}
        files = {"h.png": png(16, 16, (40, 200, 9, 255))}
        plain = self.record(self.one(base, folder="plain"))
        a = block_fields(plain)[0]
        for i, (extra, flag, slots) in enumerate((
            ({"gradient": True}, "EnableGradientMap", []),
            ({"vertexAlpha": True}, "MultiplyAlphaByVertexAlpha", []),
            ({"flipBackNormals": False}, "FlipBackfaceNormals", []),
            ({"anisotropy": 0.25}, "EnableAnisotropicSpecular", [checks.ANISOTROPY]),
            ({"height": "h.png"}, None, [checks.HEIGHT]),
        )):
            with self.subTest(extra):
                v = self.record(self.one({**base, **extra}, files, f"f{i}"))
                b, f, u = block_fields(v)
                self.assertEqual(u(0xf0) ^ checks.pbr_flags(plain), checks.FLAG[flag] if flag else 0)
                changed = {o for o in range(0, 240, 4) if a[o:o + 4] != b[o:o + 4]}
                self.assertEqual(changed, {0x54} if "anisotropy" in extra else set())
                self.assertEqual(v["flags"], plain["flags"])  # and so the same pipelines, and the same flags in a model's meshes
                self.assertEqual([i["dataOffset"] for i in v["images"]], self.MAPS + slots)
                self.assertEqual(v["images"][:3], plain["images"])
                if "anisotropy" in extra:
                    self.assertEqual(f(0x54), 0.25)

    def test_a_field_that_says_the_default_changes_nothing(self):
        plain = self.one({"kind": "cloth"}, folder="plain").resource(guid_of("m", "x"), MATERIAL)
        c = self.one({"kind": "cloth", "gradient": False, "vertexAlpha": False, "flipBackNormals": True, "anisotropy": 0}, folder="said")
        self.assertEqual(c.resource(guid_of("m", "x"), MATERIAL), plain)
        self.assertEqual(c.report["warnings"], [])

    def test_the_colour_comes_from_the_gradient_at_the_albedos_red(self):
        # a strand sheet: three greys, and one that is red alone
        greys = [(64, 64, 64, 255), (188, 188, 188, 255), (225, 225, 225, 255), (188, 10, 250, 255)]
        c = self.one({"kind": "dithered", "albedo": "a.png", "gradient": True}, {"a.png": painted(16, 16, lambda x, y: greys[x // 4])})
        self.assertEqual(c.report["warnings"], [])
        flags = checks.pbr_flags(self.record(c))
        ends = ((0.02, 0.01, 0.005), (0.9, 0.6, 0.3))
        gradient = lambda at: [a + (b - a) * at for a, b in zip(*ends)]
        places = []
        for i in range(4):
            pixel = [linear(v) for v in self.flat(c, checks.ALBEDO, i)[:3]]
            places.append(pixel[0])
            self.assertEqual(coloured(pixel, flags, gradient), gradient(pixel[0]))
            self.assertEqual(coloured(pixel, flags, None), pixel)  # nothing bound (a sword, a prop): the albedo as painted, not black
        for got, want in zip(places, (0.05, 0.50, 0.75, 0.50)):  # the numbers in materials.md
            self.assertAlmostEqual(got, want, delta=0.01)
        self.assertEqual(coloured([0.5, 0.5, 0.5], checks.pbr_flags(self.record(self.one({}, folder="off"))), gradient), [0.5] * 3)

    def test_a_tint_mask_moves_the_place_on_the_gradient(self):
        c = self.one({"tint": "#bcbcbc", "tintMask": "m.png", "gradient": True}, {"m.png": png(16, 16, (255, 0, 0, 255))})
        v = self.record(c)
        self.assertEqual([i["dataOffset"] for i in v["images"]], self.MAPS + [checks.TINT_MASKS[0]])
        pixel = [linear(p) for p in self.flat(c, checks.ALBEDO)[:3]]
        after = tinted(pixel, ((128, 255, 255),) * 3, {0: 1.0})
        # the mask multiplies first and only the red of the outcome counts, so the green and blue of that colour are lost
        self.assertEqual(coloured(after, checks.pbr_flags(v), lambda at: [at] * 3), [pixel[0] * 128 / 255] * 3)
        self.assertEqual(len([w for w in c.report["warnings"] if "materials.x.gradient: " in w and "tintMask" in w]), 1, c.report["warnings"])

    def test_without_a_map_the_strands_run_along_v(self):
        for i, (block, want) in enumerate((
            (0.5, (0, 1)), ({"strength": 0.5}, (0, 1)), ({"strength": 0.5, "rotation": 90}, (1, 0)), ({"rotation": 45}, (-1, 1)), ({"rotation": -45}, (1, 1)), ({"rotation": 360}, (0, 1)),
        )):
            with self.subTest(block):
                strand, alpha = self.direction({"anisotropy": block}, folder=f"r{i}")
                n = math.hypot(*want)
                self.assertAlmostEqual(abs(strand[0] * want[0] + strand[1] * want[1]) / n, 1, delta=0.001)  # which end is which doesn't matter
                self.assertAlmostEqual(strand[2], 0, delta=0.01)
                self.assertAlmostEqual(alpha, 1, delta=1.5 / 255)

    def test_a_map_has_gltfs_meaning(self):
        # KHR_materials_anisotropy: R and G point across the strands, where the shine stretches; B is the strength
        for i, (pixel, more, want, strength) in enumerate((
            ((255, 128, 255), {}, (0, 1), 1.0),               # glTF's default direction, +X
            ((0, 128, 255), {}, (0, 1), 1.0),                 # and its other end: the same strand
            ((128, 255, 255), {}, (1, 0), 1.0),
            ((128, 0, 128), {}, (1, 0), 128 / 255),
            ((218, 218, 64), {}, (-1, 1), 64 / 255),
            ((128, 255, 255), {"rotation": 90}, (0, 1), 1.0),  # a map of the direction along the strands
            ((128, 128, 255), {}, (0, 1), 1.0),               # no direction at all: glTF's default one, never a zero
        )):
            with self.subTest(pixel=pixel, more=more):
                strand, alpha = self.direction({"anisotropy": {"map": "d.png", **more}}, {"d.png": png(16, 16, (*pixel, 255))}, f"m{i}")
                n = math.hypot(*want)
                self.assertAlmostEqual(abs(strand[0] * want[0] + strand[1] * want[1]) / n, 1, delta=0.001)
                self.assertAlmostEqual(strand[2], 0, delta=0.01)
                self.assertAlmostEqual(alpha, strength, delta=1.5 / 255)

    def test_the_two_ends_of_one_strand_dont_cancel_in_the_mips(self):
        for i, (a, b) in enumerate((((255, 128), (0, 128)), ((128, 255), (128, 0)))):
            with self.subTest(a):
                c = self.one({"anisotropy": "d.png"}, {"d.png": painted(16, 16, lambda x, y: (*(a if (x + y) % 2 else b), 255, 255))}, f"e{i}")
                blob = c.blob(self.image(self.record(c), checks.ANISOTROPY)["content"]["hash"])
                strand = strand_of(bc7_flat(blob[-16:]))
                self.assertAlmostEqual(abs(strand[1 - i]), 1, delta=0.001)

    def test_the_shine_is_a_band_across_the_strands(self):
        c = self.one({"anisotropy": 0.5, "roughness": 0.5})
        f = block_fields(self.record(c))[1]
        texel = self.flat(c, checks.ANISOTROPY)
        strand, strength = strand_of(texel), f(0x54) * texel[3]
        tilt = lambda x, y: (x, y, math.sqrt(1 - x * x - y * y))
        across, along, none = (highlight(strand, strength, 0.5, tilt(*t)) for t in ((0.3, 0), (0, 0.3), (0, 0)))
        self.assertGreater(across, 2 * along)
        self.assertGreater(none, across)
        plain = highlight(strand, 0, 0.5, tilt(0.3, 0))
        self.assertAlmostEqual(plain, highlight(strand, 0, 0.5, tilt(0, 0.3)), places=6)

    def test_the_strength_goes_to_the_block_and_the_map_keeps_its_own(self):
        files = {"d.png": png(16, 16, (255, 128, 102, 255))}
        a = self.record(self.one({"anisotropy": {"map": "d.png", "strength": 0.3}}, files, "a"))
        b = self.record(self.one({"anisotropy": "d.png"}, files, "b"))
        self.assertAlmostEqual(block_fields(a)[1](0x54), 0.3, places=6)
        self.assertEqual(block_fields(b)[1](0x54), 1)
        self.assertEqual(self.image(a, checks.ANISOTROPY)["content"]["hash"], self.image(b, checks.ANISOTROPY)["content"]["hash"])

    def test_height_is_the_red_of_its_png(self):
        c = self.one({"height": "h.png"}, {"h.png": painted(16, 16, lambda x, y: (x * 17, 255 - x * 17, 0, 255))})
        t = self.image(self.record(c), checks.HEIGHT)
        self.assertEqual(t["format"], "BC4_unorm_block")
        row = bc4_pixels(c.blob(t["content"]["hash"]), 16, 16)[0]
        for x in range(16):
            self.assertAlmostEqual(row[x], x * 17 / 255, delta=2.5 / 255)

    def test_every_map_at_once_in_the_games_order(self):
        files = {"m.png": painted(16, 16, lambda x, y: (x * 16, 255 - x * 16, y * 16, 255)), "g.png": png(16, 16, (200, 0, 0, 255)), "d.png": png(16, 16, (255, 128, 255, 255))}
        full = {"tintMask": "m.png", "height": "g.png", "anisotropy": "d.png"}
        v = self.record(self.one(full, files, "eight"))
        self.assertEqual([i["dataOffset"] for i in v["images"]], self.MAPS + [checks.HEIGHT, *checks.TINT_MASKS, checks.ANISOTROPY])
        self.assertEqual(v["textureFeedbacks"], [{"dataOffset": 0x64, "renderMaterialImageIndices": list(range(8))}])
        # a ninth, with a glow: the loader takes eight in the list and ends the game at one more, so the direction stays out of it
        c = self.one({**full, "emissive": "#ff0000"}, files, "nine")
        v = self.record(c)
        self.assertEqual([i["dataOffset"] for i in v["images"]], [checks.EMISSIVE, *self.MAPS, checks.HEIGHT, *checks.TINT_MASKS, checks.ANISOTROPY])
        self.assertEqual(v["textureFeedbacks"][0]["renderMaterialImageIndices"], list(range(8)))
        self.assertEqual((blocks_in(c)["x"]["textures"], c.report["budget"]["streamedTextures"]["mods"]), (9, 9))

    def test_what_a_surface_cant_do_is_said(self):
        for i, (block, want) in enumerate((
            ({"anisotropy": 0.5, "emissive": "#ff0000"}, "materials.x.anisotropy: "),
            ({"anisotropy": 0.5, "kind": "emissive"}, "materials.x.anisotropy: "),
            ({"vertexAlpha": True}, "materials.x.vertexAlpha: "),
        )):
            with self.subTest(block):
                c = self.one(block, folder=f"w{i}")
                self.assertEqual(len([w for w in c.report["warnings"] if want in w]), 1, c.report["warnings"])
                self.assertEqual(list(blocks_in(c)), ["x"])

    def test_every_kind_on_the_pbr_shaders_takes_them(self):
        block = {"gradient": True, "anisotropy": 0.5, "vertexAlpha": True, "flipBackNormals": False}
        c = cook(MatMod(self.tmp, "m", {k: {"kind": k, **block} for k in Kinds.PIPELINES}), tmp=self.tmp)
        for kind, pipelines in Kinds.PIPELINES.items():
            self.record(c, kind)
            self.assertEqual(tuple(blocks_in(c)[kind]["pipelines"]), pipelines)

    def test_two_mods_with_no_map_share_the_direction(self):
        c = cook(*[MatMod(self.tmp, mod, {"x": {"anisotropy": s}}) for mod, s in (("a", 0.3), ("b", 0.8))], tmp=self.tmp)
        self.assertEqual((c.report["budget"]["materials"]["mods"], c.report["budget"]["streamedTextures"]["mods"]), (2, 4))

    def test_the_pages_example_cooks(self):
        page = (REPO / "docs/kiln/modding/materials.md").read_text(encoding="utf-8").split("## Hair")[1].split("```jsonc\n")[1].split("```")[0]
        blocks = json.loads(page)["materials"]
        files = {f: png(16, 16) for b in blocks.values() for f in (*b.values(), *(b["anisotropy"].values() if isinstance(b.get("anisotropy"), dict) else ())) if str(f).endswith(".png")}
        c = cook(MatMod(self.tmp, "m", blocks, files=files), tmp=self.tmp)
        self.assertEqual(c.report["warnings"], [])
        for name in blocks:
            self.assertTrue(checks.pbr_flags(self.record(c, name)) & checks.FLAG["EnableGradientMap"], name)

    def test_mistakes(self):
        for i, (block, want, files) in enumerate((
            ({"gradient": "hair"}, "materials.x.gradient: expected", None),
            ({"vertexAlpha": 1}, "materials.x.vertexAlpha: expected", None),
            ({"flipBackNormals": "no"}, "materials.x.flipBackNormals: expected", None),
            ({"height": 3}, "materials.x.height: expected a path", None),
            ({"height": "no.png"}, "materials.x.height: no.png: can't read it", None),
            ({"anisotropy": True}, "materials.x.anisotropy: expected", None),
            ({"anisotropy": 1.5}, "materials.x.anisotropy: 1.5 is more than 1", None),
            ({"anisotropy": {"strength": -1}}, "materials.x.anisotropy.strength: -1 is less than 0", None),
            ({"anisotropy": {"map": 3}}, "materials.x.anisotropy.map: expected a path", None),
            ({"anisotropy": {"rotation": "up"}}, "materials.x.anisotropy.rotation: expected a number", None),
            ({"anisotropy": {"angle": 3}}, "materials.x.anisotropy.angle: unknown field", None),
            ({"anisotropy": "no.png"}, "materials.x.anisotropy: no.png: can't read it", None),
            ({"anisotropy": {"map": "no.png"}}, "materials.x.anisotropy: no.png: can't read it", None),
            ({"anisotropy": "../up.png"}, "materials.x.anisotropy: ../up.png: must be relative", None),
            ({"kind": "transparent", "shader": "g.spv", "gradient": True}, "materials.x.gradient: a transparent material draws with its own shader", {"g.spv": SPV}),
        )):
            with self.subTest(want):
                c = self.one(block, files, f"bad{i}", ok=(1,))
                self.assertTrue(any(want in e for e in c.report["errors"]), c.report["errors"])
                self.assertEqual(c.report["materials"], [])


class Particles(Base):
    def test_a_particle_takes_the_materials_albedo_tint_and_light(self):
        c = cook(MatMod(self.tmp, "m", {"steel": {"kind": "metal", "albedo": "a.png", "tint": "#808080"}},
                        vfx={"fx": {"particles": [{"burst": 1, "material": "steel"}]}}, files={"a.png": png(8, 8)}), tmp=self.tmp)
        names = [r["what"] for r in c.resources_of("keen::RenderTextureResource")]
        self.assertTrue(any("a.png" in n for n in names), names)
        self.assertEqual(c.report["errors"], [])

    def test_a_particle_that_says_its_own_keeps_it(self):
        c = cook(MatMod(self.tmp, "m", {"steel": {"albedo": "a.png"}}, vfx={"fx": {"particles": [{"burst": 1, "material": "steel", "texture": "b.png", "lit": False}]}},
                        files={"a.png": png(8, 8), "b.png": png(16, 16)}), tmp=self.tmp)
        names = [r["what"] for r in c.resources_of("keen::RenderTextureResource")]
        self.assertTrue(any("b.png" in n for n in names) and not any("a.png" in n for n in names), names)

    def test_a_material_that_isnt_there(self):
        c = cook(MatMod(self.tmp, "m", {}, vfx={"fx": {"particles": [{"burst": 1, "material": "nope"}]}}), tmp=self.tmp, ok=(1,))
        self.assertIn("vfx.fx.particles[0].material: \"nope\" is no material of this mod", c.report["errors"][0])
        self.assertEqual(c.report["blocks"], [])


class Mistakes(Base):
    runs = 0

    def bad(self, block, want, files=None):
        Mistakes.runs += 1
        folder = self.tmp / f"run{Mistakes.runs}"
        c = cook(MatMod(folder, "m", {"x": block}, files=files), tmp=folder, ok=(1,))
        self.assertTrue(any(want in e for e in c.report["errors"]), c.report["errors"])
        self.assertEqual(c.report["materials"], [])

    def test_named_fields(self):
        for block, want in (
            ({"typo": 1}, "materials.x.typo: unknown field"),
            ({"kind": "plastic"}, "materials.x.kind: expected opaque"),
            ({"albedo": 3}, "materials.x.albedo: expected a path"),
            ({"tint": "red"}, "materials.x.tint: expected a colour"),
            ({"roughness": 2}, "materials.x.roughness: 2 is more than 1"),
            ({"metallic": -1}, "materials.x.metallic: -1 is less than 0"),
            ({"normal": {"strength": 1}}, "materials.x.normal.map: expected a path"),
            ({"params": "a.png", "occlusion": "b.png"}, "materials.x.params: holds metallic"),
            ({"reflectance": "params"}, "materials.x.reflectance: \"params\" reads the alpha"),
            ({"alphaTest": 0}, "materials.x.alphaTest: must be above 0"),
            ({"alphaTest": "yes"}, "materials.x.alphaTest: expected a number"),
            ({"dissolve": {"width": 0}}, "materials.x.dissolve.width: must be above 0"),
            ({"dissolve": "yes"}, "materials.x.dissolve: expected true"),
            ({"uvScale": "big"}, "materials.x.uvScale: expected a number"),
            ({"emissive": 3}, "materials.x.emissive: expected a PNG"),
            ({"shader": "my_shader.spv"}, "materials.x.shader: a surface shader draws a material of kind \"transparent\""),
            ({"shaderConstants": [1]}, "materials.x.shaderConstants: goes with a surface shader"),
            ({"was": ""}, "materials.x.was: expected the block's old name"),
        ):
            with self.subTest(want):
                self.bad(block, want)

    def test_textures_by_field(self):
        for block, want, files in (
            ({"albedo": "no.png"}, "materials.x.albedo: no.png: can't read it", None),
            ({"normal": "../up.png"}, "materials.x.normal: ../up.png: must be relative", None),
            ({"albedo": "a.png"}, "materials.x.albedo: a.png: not a PNG", {"a.png": b"nope"}),
            ({"albedo": "a.png"}, "materials.x.albedo: a.png: 3x4 is not a power of two", {"a.png": png(3, 4)}),
            ({"emissive": "a.png"}, "materials.x.emissive: a.png: 2x2 is outside 4..16384", {"a.png": png(2, 2)}),
            ({"params": "a.png"}, "materials.x.params: a.png: 32768x4 is outside 4..16384", {"a.png": png(32768, 4)}),
            ({"params": "a.png"}, "materials.x.params: a.png: 65536x4 is outside 4..16384", {"a.png": png(65536, 4)}),
        ):
            with self.subTest(want):
                self.bad(block, want, files)

    def test_material_texture_above_4096_warns_and_cooks(self):
        c = cook(MatMod(self.tmp / "bigtex", "m", {"x": {"params": "a.png"}}, files={"a.png": png(8192, 4)}), tmp=self.tmp / "bigtex")
        self.assertEqual(c.report["errors"], [])
        self.assertEqual(list(blocks_in(c)), ["x"])
        self.assertTrue(any("4096" in w for w in c.report["warnings"]), c.report["warnings"])

    def test_the_new_maps_require_png_paths_even_when_the_strength_is_zero(self):
        for field in ("anisotropy", "tintMask", "height"):
            with self.subTest(field):
                self.bad({field: "a.jpg"}, f"materials.x.{field}: expected a path to a PNG", {"a.jpg": png(8, 8)})
        self.bad({"anisotropy": {"map": "a.jpg", "strength": 0}}, "materials.x.anisotropy.map: expected a path to a PNG")
        self.bad({"anisotropy": {"map": "../a.png", "strength": 0}}, "materials.x.anisotropy.map: ../a.png: must be relative")
        self.bad({"subsurface": {"mask": "../a.png", "strength": 0}}, "materials.x.subsurface.mask: ../a.png: must be relative")

    def test_a_damaged_or_huge_picture_in_the_hair_fields(self):
        whole, claims = painted(16, 16, lambda x, y: (x * 9, y * 9, x * y, 255)), png(8, 8)
        claims = claims[:16] + struct.pack(">II", 4096, 4096) + claims[24:]  # eight rows of pixels under a header that says 4096
        cut = whole[:whole.index(b"IDAT") + 4 + 20]
        for field, block in (("height", {"height": "a.png"}), ("anisotropy", {"anisotropy": "a.png"}), ("anisotropy", {"anisotropy": {"map": "a.png", "strength": 0.5}})):
            for want, data in (
                ("can't read it", None), ("not a PNG", b""), ("not a PNG", b"nope"), ("not a PNG", whole[:20]), ("not a readable PNG", cut), ("not a readable PNG", claims),
                ("3x4 is not a power of two", png(3, 4)), ("2x2 is outside 4..16384", png(2, 2)), ("32768x4 is outside 4..16384", png(32768, 4)),
            ):
                with self.subTest(block=block, want=want):
                    self.bad(block, f"materials.x.{field}: a.png: {want}", None if data is None else {"a.png": data})
        self.bad({"height": "../a.png"}, "materials.x.height: ../a.png: must be relative")
        self.bad({"anisotropy": "../a.png"}, "materials.x.anisotropy: ../a.png: must be relative")

    def test_a_small_picture_that_unpacks_to_a_quarter_gigabyte(self):
        head, data = png(8, 8), zlib.compress(bytes(256 << 20), 1)
        at = head.index(b"IDAT") - 4
        bomb = head[:at] + struct.pack(">I", len(data)) + b"IDAT" + data + struct.pack(">I", zlib.crc32(b"IDAT" + data)) + head[-12:]
        for field in ("albedo", "height", "anisotropy"):
            with self.subTest(field):
                self.bad({field: "a.png"}, f"materials.x.{field}: a.png: not a readable PNG: its data unpacks to more than 8x8 pixels hold", {"a.png": bomb})

    def test_one_bad_block_doesnt_take_the_others(self):
        c = cook(MatMod(self.tmp, "m", {"bad": {"roughness": 9}, "good": {}}), tmp=self.tmp, ok=(1,))
        self.assertEqual(list(blocks_in(c)), ["good"])

    def test_two_blocks_with_one_id(self):
        c = cook(MatMod(self.tmp, "m", {"a": {}, "b": {"was": "a"}}), tmp=self.tmp, ok=(1,))
        self.assertIn("\"was\" names the id of another block", c.report["errors"][0])

    def test_the_manifest_rule(self):
        c = cook(MatMod(self.tmp, "m", {"a": {}}, clients="kiln"), tmp=self.tmp, ok=(1,))
        self.assertIn("needs \"clients\": \"mod\"", c.report["refusedMods"][0])
        self.assertEqual(c.report["materials"], [])

    def test_a_server_mod_is_skipped(self):
        c = cook(MatMod(self.tmp, "m", {"a": {}}, side="server", clients="none"), tmp=self.tmp)
        self.assertEqual(c.report["materials"], [])
        self.assertIn("side \"server\"", c.stderr)

    def test_values_above_known_ranges_warn_and_cook(self):
        block = {
            "albedo": "big.png",
            "normal": {"map": "small.png", "strength": 24},
            "reflectance": 2,
            "emissive": {"color": "#ffffff", "exposure": 2},
            "translucent": 2,
            "dissolve": {"width": 2, "noiseBlend": 2},
        }
        c = cook(MatMod(self.tmp / "warn", "m", {"big": block}, files={"big.png": png(8192, 8), "small.png": png(8, 8)}),
                 extra=("--counts", "materials=4096"), tmp=self.tmp / "warn")
        self.assertEqual(c.report["errors"], [])
        self.assertEqual(c.report["refusedMods"], [])
        self.assertIn("big", blocks_in(c))
        warns = "\n".join(c.report["warnings"])
        for needle in ("normal.strength", "reflectance", "emissive.exposure", "translucent",
                       "dissolve.width", "dissolve.noiseBlend", "8192x8", "materials"):
            self.assertIn(needle, warns)


class Budget(Base):
    def test_the_room_is_what_the_game_leaves(self):
        b = json.loads(run("budget").stdout)
        self.assertEqual(b["materials"], {"game": 3471, "capacity": 4096, "room": 625})
        self.assertEqual(b["streamedTextures"], {"game": 14169, "capacity": 16383, "room": 2214})

    def test_the_last_material_fits_and_over_4096_warns_and_admits(self):
        one = {"a": {"tint": "#112233"}}
        c = cook(MatMod(self.tmp / "ok", "m", one), extra=("--counts", "materials=4095"), tmp=self.tmp / "ok")
        self.assertEqual(c.report["budget"]["materials"]["mods"], 1)
        self.assertEqual(c.report["warnings"], [])
        # Material pool overflow is non-fatal (an extra material simply doesn't draw), so it warns rather than refusing the mod.
        c = cook(MatMod(self.tmp / "over", "m", one), extra=("--counts", "materials=4096"), tmp=self.tmp / "over")
        self.assertEqual(c.report["refusedMods"], [])
        self.assertIn("materials: needs 1, 0 left", "\n".join(c.report["warnings"]))
        self.assertTrue(any("4096" in w for w in c.report["warnings"]), c.report["warnings"])
        self.assertEqual(len(c.report["materials"]), 1)

    def test_the_last_textures_fit_and_the_next_do_not(self):
        one = {"a": {"tint": "#112233"}}  # albedo, normal, params
        c = cook(MatMod(self.tmp / "ok", "m", one), extra=("--counts", "streamedTextures=16380"), tmp=self.tmp / "ok")
        self.assertEqual(c.report["budget"]["streamedTextures"]["mods"], 3)
        c = cook(MatMod(self.tmp / "no", "m", one), extra=("--counts", "streamedTextures=16381"), tmp=self.tmp / "no", ok=(1,))
        self.assertIn("streamed textures: needs 3, 2 left", c.report["refusedMods"][0])

    def test_the_budget_is_shared_by_all_mods_in_load_order(self):
        a = MatMod(self.tmp / "mat", "a", {"x": {"tint": "#010203"}})
        b = MatMod(self.tmp / "mat", "b", {"y": {"tint": "#040506"}})
        c = cook(a, b, extra=("--counts", "materials=4095"), tmp=self.tmp / "mat")
        self.assertEqual([m["mod"] for m in c.report["materials"]], ["a", "b"])
        self.assertEqual(c.report["refusedMods"], [])
        self.assertTrue(any(w.startswith("b:") and "materials: needs 1, 0 left" in w and "4096" in w for w in c.report["warnings"]), c.report["warnings"])
        # Streamed texture overflow is fatal on the client, so it still refuses the mod that crosses the cap.
        ta = MatMod(self.tmp / "tex", "a", {"x": {"tint": "#010203"}})
        tb = MatMod(self.tmp / "tex", "b", {"y": {"tint": "#040506"}})
        tc = cook(ta, tb, extra=("--counts", "streamedTextures=16380"), tmp=self.tmp / "tex", ok=(1,))
        self.assertEqual([m["mod"] for m in tc.report["materials"]], ["a"])
        self.assertTrue(tc.report["refusedMods"][0].startswith("b:"))

    def test_a_texture_two_mods_share_counts_once(self):
        a = MatMod(self.tmp, "a", {"x": {"tint": "#010203"}})
        b = MatMod(self.tmp, "b", {"y": {"tint": "#010203"}})
        c = cook(a, b, tmp=self.tmp)
        self.assertEqual(c.report["budget"]["streamedTextures"]["mods"], 3)
        self.assertEqual(c.report["budget"]["materials"]["mods"], 2)

    def test_too_many_vfx_also_refuses_the_mods_materials(self):
        c = cook(MatMod(self.tmp, "m", {"x": {}}, vfx={"v": {"light": {}}}), extra=("--counts", "vfx=2048"), tmp=self.tmp, ok=(1,))
        self.assertEqual(c.report["materials"], [])
        self.assertIn("VFX: needs 1, 0 left", c.report["refusedMods"][0])


class Writer(Base):
    def _roundtrip(self, records):
        f = self.tmp / "records.bin"
        with open(f, "wb") as out:
            for r in records:
                out.write(struct.pack("<I", len(r)))
                out.write(r)
        p = run("material-roundtrip", f, ok=(0, 1))
        return json.loads(p.stdout), p.returncode

    def test_what_it_builds_it_reads_back(self):
        c = cook(MatMod(self.tmp, "m", {"x": {"emissive": "#fff"}, "y": {"kind": "dithered"}}), tmp=self.tmp)
        recs = [(c.out / r["file"]).read_bytes() for r in c.resources_of(MATERIAL)]
        got, rc = self._roundtrip(recs)
        self.assertEqual((rc, got["records"], got["identical"]), (0, 2, 2))

    def test_a_cut_resource_is_refused_not_read_past_its_end(self):
        c = cook(MatMod(self.tmp, "m", {"x": {}}), tmp=self.tmp)
        raw = (c.out / c.resources_of(MATERIAL)[0]["file"]).read_bytes()
        got, rc = self._roundtrip([raw[:39], raw[:60]])
        self.assertEqual(rc, 1)
        self.assertEqual(got["identical"], 0)
        self.assertEqual(len(got["different"]), 2)


class Schema(Base):
    @classmethod
    def setUpClass(cls):
        cls.schema = json.loads((REPO / "schema" / "kiln-vfx.schema.json").read_text())

    def check(self, block):
        return validate(block, self.schema["$defs"]["material"], self.schema)

    def test_the_same_fields_as_the_builder(self):
        c = cook(MatMod(self.tmp, "m", {"bad": {"zzz": 1}}), tmp=self.tmp, ok=(1,))
        line = next(e for e in c.report["errors"] if "unknown field; there are " in e)
        known = set(line.split("unknown field; there are ")[1].split(", "))
        self.assertEqual(known | {"comment"}, set(self.schema["$defs"]["material"]["properties"]))

    def test_the_same_kinds_as_the_builder(self):
        for kind in self.schema["$defs"]["material"]["properties"]["kind"]["enum"]:
            block = {"kind": kind, "shader": "s.spv"} if kind == "transparent" else {"kind": kind}
            self.assertEqual(self.check(block), [], kind)
            cook(MatMod(self.tmp / kind, "m", {"x": block}, files={"s.spv": SPV}), tmp=self.tmp / kind)

    def test_a_transparent_block_the_schema_takes_the_builder_takes(self):
        block = {"kind": "transparent", "tint": "#80c0ff", "shader": "fx/glass.spv", "shaderConstants": [0.5, -2, 1e3], "was": "old", "comment": "x"}
        self.assertEqual(self.check(block), [])
        c = cook(MatMod(self.tmp, "m", {"x": block}, files={"fx/glass.spv": SPV}), tmp=self.tmp)
        self.assertEqual(list(blocks_in(c)), ["x"])

    def test_transparent_mistakes_the_schema_catches_too(self):
        for block in ({"kind": "transparent"}, {"kind": "transparent", "shader": "s.png"}, {"kind": "transparent", "shader": "s.spv", "albedo": "a.png"},
                      {"kind": "transparent", "shader": "s.spv", "replaces": "00000000-0000-0000-0000-000000000000"},
                      {"kind": "transparent", "shader": "s.spv", "shaderConstants": [0] * 17}, {"kind": "transparent", "shader": "s.spv", "shaderConstants": ["a"]},
                      {"shader": "s.spv"}, {"kind": "opaque", "shaderConstants": [1]}):
            with self.subTest(block):
                self.assertTrue(self.check(block))

    def test_what_the_schema_takes_the_builder_takes(self):
        block = {"kind": "metal", "albedo": "t.png", "tint": "#fff", "normal": {"map": "t.png", "strength": 2, "yDown": True, "comment": "x"}, "metallicRoughness": "t.png", "occlusion": "t.png", "tintMask": "t.png",
                 "roughness": 0.5, "metallic": 0.5, "reflectance": 0.5, "emissive": {"map": "t.png", "color": "#000", "strength": 2, "exposure": 0.5, "comment": 1}, "alphaTest": 0.5, "doubleSided": True,
                 "shadows": False, "contactShadows": False, "frost": False, "snow": False, "wetness": False, "vertexColor": True, "vertexAlpha": True, "flipBackNormals": False, "gradient": True, "height": "t.png",
                 "anisotropy": {"map": "t.png", "strength": 0.5, "rotation": 90, "comment": 1}, "translucent": 0.5,
                 "dissolve": {"color": "#fff", "width": 0.1, "noiseTiling": 1, "noiseBlend": 0.5, "comment": 1}, "uvScale": [1, 2], "was": "old", "comment": "y"}
        self.assertEqual(self.check(block), [])
        c = cook(MatMod(self.tmp, "m", {"x": block}, files={"t.png": png(8, 8)}), tmp=self.tmp)
        self.assertEqual(list(blocks_in(c)), ["x"])

    def test_mistakes_the_schema_catches_too(self):
        for block in ({"typo": 1}, {"kind": "plastic"}, {"albedo": "a.tga"}, {"tintMask": "a.tga"}, {"tintMask": 1}, {"gradient": "hair"}, {"anisotropy": 2}, {"anisotropy": "a.tga"}, {"anisotropy": {"angle": 1}}, {"height": 1}, {"vertexAlpha": 1}, {"flipBackNormals": 0}, {"tint": "red"}, {"roughness": 2}, {"emissive": 3}, {"alphaTest": 0}, {"dissolve": {"width": 0}}, {"uvScale": "big"}):
            with self.subTest(block):
                self.assertTrue(self.check(block))


@unittest.skipUnless(HAS_GAME, "the game isn't installed")
class WithTheGame(Base):
    """Read-only against the installed client. Nothing from it goes into the repo."""

    @classmethod
    def setUpClass(cls):
        os.environ.setdefault("KILN_OUT", str(Path(tempfile.gettempdir()) / "kiln-vfxcook-test"))
        from kfc.archive import Kfc
        from kfc.blob import Decoder
        from kfc.blobwrite import Encoder
        from kfc.refl import TypeDb
        cls.kfc = Kfc(GAME)
        # The game's own archive: in a game with EML mods the installed one holds the mods' resources in place of the
        # game's (a body texture mod replaces four player materials), and those are not the game's data.
        cls.own = Kfc.unpatched(GAME) or cls.kfc
        cls.types = TypeDb.from_exe(GAME / "enshrouded.exe")
        cls.dec = Decoder(cls.types, max_array=1 << 26)
        cls.enc = Encoder(cls.types)
        cls.th = cls.types.get(MATERIAL)["hash"]
        cls.keys = list(cls.kfc.resources_of_type(cls.th))

    def test_every_game_material_rewrites_byte_identical(self):
        f = self.tmp / "records.bin"
        with open(f, "wb") as out:
            for k in self.keys:
                raw = self.kfc.read(k)
                out.write(struct.pack("<I", len(raw)))
                out.write(raw)
        got = json.loads(run("material-roundtrip", f).stdout)
        self.assertEqual(got, {"records": 3526, "identical": 3526, "different": []})

    def problems(self, kfc):
        bad = {}
        for k in kfc.resources_of_type(self.th):
            problems = checks.check_material(k.guid, self.dec.decode(self.th, kfc.read(k)))
            if problems:
                bad[k.guid] = problems
        return bad

    def test_the_rules_hold_for_every_game_material(self):
        self.maxDiff = None
        self.assertEqual(self.problems(self.own), {})

    def test_in_a_patched_game_only_a_mods_materials_break_the_rules(self):
        # The rules describe what the game's own tools write. A material another tool wrote (an EML mod's) may differ
        # in shape and still load; one of the game's own may not.
        if self.own is self.kfc:
            self.skipTest("the installed game's archive is not patched by a mod loader")
        own = {k.guid: k for k in self.own.resources_of_type(self.th)}
        installed = {k.guid: k for k in self.kfc.resources_of_type(self.th)}
        for guid in self.problems(self.kfc):
            with self.subTest(guid):
                self.assertTrue(guid not in own or self.kfc.read(installed[guid]) != self.own.read(own[guid]),
                                "a material that is byte for byte the game's breaks a rule in the installed archive")

    def test_what_is_built_decodes_with_the_games_reflection(self):
        c = cook(MatMod(self.tmp, "m", {"x": {"emissive": "#fff", "dissolve": True}}), tmp=self.tmp)
        raw = c.resource(guid_of("m", "x"), MATERIAL)
        v = self.dec.decode(self.th, raw)
        self.assertEqual(self.enc.encode(self.th, v), raw)
        self.assertEqual(checks.check_material(guid_of("m", "x"), v, strict=True), [])
        # the block as the game's type
        block = self.dec.decode(self.types.get("keen::PbrRfxRenderMaterial")["hash"], checks.block_bytes(v))
        self.assertEqual(block["emissiveMapShaderData"][0]["exposureCorrectionFactor"], 0.75)
        self.assertEqual(block["texCoordScaling"][0], {"x": 1.0, "y": 1.0})

    def test_the_layouts_match_this_build(self):
        d = json.loads(run("fingerprint", "--exe", GAME / "enshrouded.exe").stdout)
        self.assertTrue(d["materialLayoutsOk"], d.get("materialDifference"))
        self.assertTrue(d["surfaceLayoutsOk"], d.get("surfaceDifference"))

    def test_a_transparent_record_decodes_with_the_games_reflection(self):
        c = cook(MatMod(self.tmp, "m", {"veil": {"kind": "transparent", "tint": "#ffffff", "shader": "g.spv"}}, files={"g.spv": SPV}), tmp=self.tmp)
        raw = c.resource(guid_of("m", "veil"), MATERIAL)
        v = self.dec.decode(self.th, raw)
        self.assertEqual(self.enc.encode(self.th, v), raw)
        self.assertEqual((v["effectId"], v["flags"], v["images"], v["textureFeedbacks"]), ("Grid", [], [], []))
        grid = self.types.get("keen::GridRfxRenderMaterial")
        self.assertEqual((v["dataTypeSignature"]["value"], grid["size"]), (grid["layout"], 40))
        block = self.dec.decode(grid["hash"], checks.block_bytes(v))
        self.assertAlmostEqual(block["axisSize"], 0.5, places=4)
        self.assertAlmostEqual(block["lineSize"], 0.9, places=4)
        four = lambda c: [c[k] for k in ("x", "y", "z", "w")] if isinstance(c, dict) else list(c)
        self.assertEqual((four(block["color0"]), four(block["color1"])), ([0.5] * 4, [0.75] * 4))

    def test_the_budget_counts_match_this_build(self):
        # Distinct textures of the 8 types the renderer lists at boot. GameCounts holds this: it can't be read at boot without decompressing resources.
        seen = set()

        def walk(v):
            if isinstance(v, dict):
                if "mipTailContent" in v and "content" in v:
                    h = v["content"]["hash"]
                    if h["size"]:
                        seen.add((h["size"], h["hash0"], h["hash1"], h["hash2"]))
                    return
                for x in v.values():
                    walk(x)
            elif isinstance(v, list):
                for x in v:
                    walk(x)
        for name in ("BuildingMaterialBlendingResource", "CardClusterResource", "RenderDecal", "DetailScatterResource", "GiVoxelBuildingMaterialResource", "RenderMaterialResource",
                     "SimpleWorldMaterialResource", "WorldMaterialBlending2Resource"):
            ty = self.types.get("keen::" + name)
            for k in self.kfc.resources_of_type(ty["hash"]):
                walk(self.dec.decode(ty["hash"], self.kfc.read(k)))
        b = json.loads(run("budget", "--kfc", GAME / "enshrouded.kfc").stdout)
        self.assertEqual(b["streamedTextures"]["game"], len(seen))
        pbr = sum(1 for k in self.keys if self.kfc.read(k)[0] == 1)
        self.assertEqual(b["materials"]["game"], pbr)

    def test_each_kinds_pipelines_exist(self):
        th = self.types.get("keen::GpcResource")["hash"]
        names = set()
        for k in self.kfc.resources_of_type(th):
            v = self.dec.decode(th, self.kfc.read(k))
            if v["debugName"] == "renderer/renderer.gpc":
                names = {p["name"] for p in v["rasterPipelines"]}
        for kind, want in Kinds.PIPELINES.items():
            for p in want:
                self.assertIn(p, names, kind)


if __name__ == "__main__":
    unittest.main()
