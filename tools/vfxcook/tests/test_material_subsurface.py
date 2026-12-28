# SPDX-License-Identifier: MIT
"""Light under the skin. Exercise the portable cook and read back the bytes it serves."""
import hashlib
import itertools
import json
import math
import struct
import zlib

from test_material import (Base, MATERIAL, MatMod, REPO, block_fields, blocks_in, checker, checks, cook, decoded,
                           guid_of, painted, png, run, validate)


def stripes(w, h, values):
    """Sharp vertical edges within every BC4 block, in the red channel only."""
    def chunk(t, data):
        return struct.pack(">I", len(data)) + t + data + struct.pack(">I", zlib.crc32(t + data))
    row = b"\0" + b"".join(bytes([values[x % len(values)], 99, 187, 255]) for x in range(w))
    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, 6, 0, 0, 0))
            + chunk(b"IDAT", zlib.compress(row * h)) + chunk(b"IEND", b""))


def bc4(block):
    a, b = block[0], block[1]
    n = 7 if a > b else 5
    table = [a, b] + [((n - i) * a + i * b) / n for i in range(1, n)] + [0, 255]
    indices = int.from_bytes(block[2:8], "little")
    return [table[(indices >> (i * 3)) & 7] for i in range(16)]


class Subsurface(Base):
    def test_unmarked_resources_match_pre_feature_cook(self):
        before = {"plain": "08b2365a8cb61f9051ed9c7c20da5d1344de5f6e25d30497717c504d4c869442",
                  "edge": "93977cbc6c8c73899ee4a7c16f1e0de1dbb5b5b7c7e6f60e8de6e5a94034fe69"}
        for i, extra in enumerate([{}, {"subsurface": False}, {"subsurface": {"radius": 0}},
                                   {"subsurface": {"strength": 0, "mask": "missing.png"}}, {"subsurface": {"color": "#000000"}}]):
            root = self.tmp / str(i)
            edge = {"kind": "foliage", "tint": "#abbccd", "albedo": "pattern.png", "emissive": {"map": "pattern.png", "strength": 2},
                    "normal": "pattern.png", "translucent": 0.3}
            c = cook(MatMod(root, "m", {"plain": extra, "edge": {**edge, **extra}}, files={"pattern.png": checker(16, 32)}), tmp=root)
            for name, expected in before.items():
                self.assertEqual(hashlib.sha256(c.resource(guid_of("m", name), MATERIAL)).hexdigest(), expected)
                self.assertNotIn("subsurface", blocks_in(c)[name])
            self.assertEqual(len(c.report["warnings"]), 2 if i >= 2 else 0)

    def test_parameters(self):
        cases = list(itertools.product(["ff6e40", "884421", "03CC00"], [0.5, 1, 6, 12.5, 64], [0.05, 0.5, 1]))
        blocks = {f"s{i}": {"subsurface": {"color": "#" + color, "radius": r, "strength": s}}
                  for i, (color, r, s) in enumerate(cases)}
        blocks["skin"] = {"subsurface": True}
        blocks["thin"] = {"subsurface": {}, "translucent": 0.7}
        m = MatMod(self.tmp, "m", blocks)
        c = cook(m, tmp=self.tmp)
        report = json.loads(run("check", "--mod", m.dir).stdout)
        self.assertEqual(report["materials"], c.report["materials"])
        self.assertTrue(all(b["subsurface"] for b in report["materials"]))
        self.assertEqual(report["budget"]["streamedTextures"]["mods"], 3)
        for (name, _), (color, radius, strength) in zip(blocks.items(), cases + [("ff6e40", 6, 1)] * 2):
            data, f, u = block_fields(decoded(c, "m", name))
            rgb = sum(int(x / 255 * 31 + 0.5) << (5 * i) for i, x in enumerate(bytes.fromhex(color)))
            word = 0x3e000000 | rgb | int(strength * 31 + 0.5) << 15 | int(math.log2(radius * 2) * 31 / 7 + 0.5) << 20
            self.assertEqual(len(data), 244)
            self.assertEqual(u(0x8c), word, name)
            self.assertEqual(u(0xf0), 0x80000020 | (0x4000 if name == "thin" else 0))
            self.assertAlmostEqual(f(0xa0), 0.7 if name == "thin" else 0)
            self.assertEqual(u(0xa4), 0)

    def test_clamp_and_unknown_fields(self):
        schema = json.loads((REPO / "schema/kiln-vfx.schema.json").read_text())
        def problems(block):
            return validate(block, schema["$defs"]["material"], schema)
        good = {"large": {"subsurface": {"radius": 100, "strength": 2, "comment": "bright"}},
                "small": {"subsurface": {"radius": 0.01}}, "off": {"subsurface": {"strength": -1}}}
        bad = {f"bad{i}": {"subsurface": s} for i, s in enumerate([1, "yes", [], {"color": "#fff"}, {"color": "ff6e40"},
               {"color": "#ggff00"}, {"raduis": 1}, {"mask": 2}, {"thickness": "a.jpg"}, {"strength": False}, {"radius": "4"}])}
        self.assertTrue(all(not problems(b) for b in good.values()))
        self.assertTrue(all(problems(b) for b in bad.values()))
        c = cook(MatMod(self.tmp, "m", {**good, **bad}), tmp=self.tmp, ok=(1,))
        self.assertEqual(set(blocks_in(c)), set(good))
        self.assertEqual(len(c.report["errors"]), len(bad))
        fields = next(e for e in c.report["errors"] if "unknown field" in e).split("there are ")[1]
        self.assertEqual(set(fields.split(", ")) | {"comment"}, set(schema["$defs"]["subsurface"]["oneOf"][1]["properties"]))
        for name, field, original, result in [("large", "radius", "100", "64"), ("large", "strength", "2", "1"),
                                              ("small", "radius", "0.01", "0.5"), ("off", "strength", "-1", "0")]:
            self.assertIn(f"materials.{name}.subsurface.{field}: {original} ", c.stderr)
            self.assertIn(f"using {result}", c.stderr)
        self.assertEqual(block_fields(decoded(c, "m", "large"))[2](0x8c) >> 20 & 31, 31)
        self.assertEqual(block_fields(decoded(c, "m", "small"))[2](0x8c) >> 20 & 31, 0)
        self.assertNotIn("subsurface", blocks_in(c)["off"])

    def test_bc4_edges_and_streaming(self):
        maps = {"mask": "mask.png", "thickness": "t.png"}
        files = {"mask.png": stripes(256, 128, [0, 230, 255, 255]), "t.png": stripes(256, 256, [0, 0, 255, 0])}
        c = cook(MatMod(self.tmp, "m", {"x": {"subsurface": maps, "translucent": 0.8},
                                       "y": {"subsurface": {**maps, "radius": 8}}}, files=files), tmp=self.tmp)
        self.assertIn("materials.x.translucent", c.stderr)
        self.assertEqual(c.report["budget"]["streamedTextures"]["mods"], 4)
        for name in ["x", "y"]:
            v = decoded(c, "m", name)
            _, f, u = block_fields(v)
            self.assertTrue(u(0x8c) >> 31)
            self.assertEqual(f(0xa0), 1 / 1024)
            self.assertEqual(u(0xa4), 0)
            self.assertEqual([i["dataOffset"] for i in v["images"]], [20, 28, 44, 164])
            self.assertEqual(v["textureFeedbacks"], [{"dataOffset": 100, "renderMaterialImageIndices": [0, 1, 2]}])
            t = v["images"][-1]["texture"]
            self.assertEqual((t["width"], t["height"], t["levelCount"]), (256, 256, 9))
            self.assertIn(t["format"], (139, "BC4_unorm_block"))  # the layout names it once it knows the format
            chain = c.blob(t["content"]["hash"])
            self.assertTrue(chain.endswith(c.blob(t["mipTailContent"]["hash"])))
            for i in range(0, 256 * 256 // 2, 8):
                self.assertEqual(bc4(chain[i:i + 8]), [0, 29, 32, 255] * 4)

    def test_beside_the_fields_of_skin_and_hair(self):
        # every map a material can have: ten, one word and one list for both features
        glow = {"albedo": "a.png", "emissive": "e.png", "normal": "n.png"}
        worn = {"tintMask": "m.png", "height": "g.png", "gradient": True, "anisotropy": {"map": "d.png", "strength": 0.5}}
        light = {"subsurface": {"mask": "s.png", "thickness": "t.png"}}
        files = {"a.png": checker(16, 16), "e.png": checker(32, 16), "n.png": checker(16, 16), "m.png": painted(16, 16, lambda x, y: (x * 16, 255 - x * 16, y * 16, 255)),
                 "g.png": png(16, 16, (200, 0, 0, 255)), "d.png": png(16, 16, (255, 128, 255, 255)),
                 "s.png": stripes(16, 16, [0, 230, 255, 255]), "t.png": stripes(16, 16, [0, 0, 255, 0])}
        c = cook(MatMod(self.tmp, "m", {"plain": glow, "worn": {**glow, **worn}, "light": {**glow, **light}, "both": {**glow, **worn, **light}}, files=files), tmp=self.tmp)
        v = {name: decoded(c, "m", name) for name in blocks_in(c)}
        self.assertEqual(len(v), 4)
        for name, x in v.items():
            self.assertEqual(checks.check_material(guid_of("m", name), x, strict=True), [], name)
        slots = lambda name: [i["dataOffset"] for i in v[name]["images"]]
        first = [checks.EMISSIVE, checks.ALBEDO, checks.NORMAL, checks.PARAMS]
        self.assertEqual(slots("both"), first + [checks.HEIGHT, *checks.TINT_MASKS, checks.ANISOTROPY, checks.TRANSLUCENCY])
        pixels = lambda name: [i["texture"]["content"]["hash"] for i in v[name]["images"]]
        self.assertEqual(pixels("both"), pixels("worn") + pixels("light")[-1:])  # each feature's textures are the ones it has alone
        self.assertEqual(v["both"]["textureFeedbacks"], [{"dataOffset": 100, "renderMaterialImageIndices": list(range(8))}])  # the loader's most
        self.assertEqual((blocks_in(c)["both"]["textures"], c.report["budget"]["streamedTextures"]["mods"]), (10, 10))
        plain, worn, light, both = (block_fields(v[name])[0] for name in ("plain", "worn", "light", "both"))
        for at in range(0, 244, 4):  # and no field of the block is wanted by both, but for the flags
            a, b, o, x = (struct.unpack_from("<I", d, at)[0] for d in (worn, light, plain, both))
            if at == 0xf0:
                self.assertEqual(x, a | b)
            else:
                self.assertTrue(o in (a, b), hex(at))
                self.assertEqual(x, a if b == o else b, hex(at))

    def test_a_surface_with_the_shine_of_hair_keeps_the_games_light_and_says_so(self):
        blocks = {"a": {"subsurface": True, "anisotropy": 0.5}, "b": {"subsurface": True, "anisotropy": 0}, "c": {"subsurface": True, "gradient": True, "vertexColor": True},
                  "d": {"subsurface": False, "anisotropy": 0.5}, "e": {"subsurface": {"radius": 0}, "anisotropy": 0.5}}
        c = cook(MatMod(self.tmp, "m", blocks), tmp=self.tmp)
        self.assertEqual([w for w in c.report["warnings"] if "anisotropy" in w], [w for w in c.report["warnings"] if "materials.a.subsurface: " in w])
        self.assertEqual(len(c.report["warnings"]), 2, c.report["warnings"])  # and the radius of e

    def test_an_edit_takes_none_of_them(self):
        fields = {"tintMask": "m.png", "gradient": True, "anisotropy": 0.5, "height": "m.png", "vertexAlpha": True, "flipBackNormals": False}
        edit = {"edits": "39745562-5d58-4749-bc64-582e5630324a", "subsurface": True}
        m = MatMod(self.tmp, "m", {f"x{i}": {**edit, k: value} for i, (k, value) in enumerate(fields.items())}, files={"m.png": png(16, 16, (255, 0, 0, 255))})
        report = json.loads(run("check", "--mod", m.dir, ok=(1,)).stdout)
        self.assertFalse(report["materials"])
        for i, field in enumerate(fields):
            self.assertTrue(any(f"materials.x{i}.{field}: edits takes only subsurface and comment" in e for e in report["errors"]), report["errors"])

    def test_a_half_thin_edge_does_not_turn_a_ninety_percent_mask_into_full_strength(self):
        # The same block may contain both the mask edge and a thickness gradient.
        files = {"m.png": stripes(16, 16, [0, 230, 255, 255]), "t.png": stripes(16, 16, [0, 0, 255, 128])}
        c = cook(MatMod(self.tmp, "m", {"x": {"subsurface": {"mask": "m.png", "thickness": "t.png"}}}, files=files), tmp=self.tmp)
        t = decoded(c, "m", "x")["images"][-1]["texture"]
        black, partial, full, thin = bc4(c.blob(t["content"]["hash"])[:8])[:4]
        self.assertEqual(black, 0)
        self.assertTrue(26 <= partial < 31, partial)
        self.assertTrue(32 <= full <= 35, full)
        self.assertGreater(thin, 36)

    def test_sharp_edges_on_the_sample_runes(self):
        # The sample's white angular strokes on black cross all four mask values.
        files = {"t.png": (REPO / "mods/samples/MaterialSample/textures/runes.png").read_bytes(),
                 "m.png": stripes(256, 256, [0, 230, 255, 255])}
        c = cook(MatMod(self.tmp, "m", {"x": {"subsurface": {"mask": "m.png", "thickness": "t.png"}}}, files=files), tmp=self.tmp)
        t = decoded(c, "m", "x")["images"][-1]["texture"]
        chain = c.blob(t["content"]["hash"])
        edges = 0
        for i in range(0, 256 * 256 // 2, 8):
            block = bc4(chain[i:i + 8])
            self.assertEqual(block[::4], [0] * 4)
            self.assertTrue(all(26 <= x < 31 for x in block[1::4]))
            full = set(block[2::4] + block[3::4])
            self.assertLessEqual(full, {32, 255})
            edges += len(full) == 2
        self.assertGreater(edges, 50)

    def test_mask_only_and_thickness_only(self):
        cases = [({"mask": "white.png"}, 0, 32), ({"mask": "white.png"}, 0.5, 145),
                 ({"thickness": "white.png"}, 0, 32), ({"thickness": "black.png"}, 0, 255)]
        c = cook(MatMod(self.tmp, "m", {f"x{i}": {"subsurface": s, "translucent": v} for i, (s, v, _) in enumerate(cases)},
                        files={"white.png": png(16, 16), "black.png": png(16, 16, (0, 255, 255, 255))}), tmp=self.tmp)
        for i, (_, _, expected) in enumerate(cases):
            t = decoded(c, "m", f"x{i}")["images"][-1]["texture"]
            self.assertEqual(bc4(c.blob(t["content"]["hash"])[:8]), [expected] * 16)

    def test_edit_shape_and_offline_check(self):
        target = "39745562-5d58-4749-bc64-582e5630324a"
        schema = json.loads((REPO / "schema/kiln-vfx.schema.json").read_text())
        material = schema["$defs"]["material"]
        edit = {"edits": target, "subsurface": {"mask": "m.png"}, "comment": "keep the surface"}
        rule, = [r["then"] for r in [material, *material.get("allOf", [])] if r.get("if") == {"required": ["edits"]}]
        self.assertEqual(validate(edit, material, schema), [])
        self.assertEqual(validate(edit, rule, schema), [])
        m = MatMod(self.tmp, "author", {"face": edit}, files={"m.png": png(16, 16)})
        report = json.loads(run("check", "--mod", m.dir).stdout)
        block, = report["materials"]
        self.assertTrue(block["edits"] and block["subsurface"])
        self.assertEqual((block["guid"], block["textures"]), (target, 1))
        self.assertEqual(report["budget"]["materials"]["mods"], 0)
        self.assertEqual(report["budget"]["streamedTextures"]["mods"], 1)
        self.assertFalse(cook(m, tmp=self.tmp).resources_of(MATERIAL))
        mistakes = [{**edit, "replaces": target}, {**edit, "kind": "metal"}, {**edit, "translucent": 0},
                    {**edit, "was": "past"}, {"edits": target}, {**edit, "edits": "head"}]
        for bad in mistakes:
            self.assertTrue(validate(bad, material, schema) or validate(bad, rule, schema))
        bad = MatMod(self.tmp, "bad", {f"x{i}": b for i, b in enumerate(mistakes)})
        report = json.loads(run("check", "--mod", bad.dir, ok=(1,)).stdout)
        self.assertFalse(report["materials"])
        self.assertEqual(len(report["errors"]), len(mistakes))
