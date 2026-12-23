# SPDX-License-Identifier: MIT
"""Particle ABI 2 in the builder: spawn shapes, velocity stretch, per-play parameters, and a mod's own particle module (ShaderBlock).

    python3 -m unittest discover -s tools/vfxcook/tests -p 'test_vfx_abi2*'

Bytes are read back with the hand-written layouts and the parameter layout of kiln_vfx_params.h. What these do on a GPU is in
native/services/vfx/shaders/test (test_starter.py Shapes/Stretch/PlayParameters, test_mod_module.py).
"""
import json
import re
import shutil
import struct
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
from test_vfxcook import DEC, P, Mod, checks, cook, png, run, sprite  # noqa: E402

REPO = HERE.parents[2]
SAMPLE = REPO / "mods/samples/ShaderSample"


def block_words(c, name):
    v = c.decoded(c.blocks()[name]["guid"], "keen::VfxResource")
    data = checks.resource_data(v)
    child = v["particles"][1]
    start = child["evaluateParametersGpuResourceDataRange"]["start"]
    return v, data[start:start + child["evaluateParametersGpuResourceDataRange"]["count"]]


def u32(b, k):
    return struct.unpack_from("<I", b, P[k])[0]


def f32(b, k):
    return struct.unpack_from("<f", b, P[k])[0]


class Base(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.mkdtemp(prefix="vfx-abi2-")

    def tearDown(self):
        shutil.rmtree(self.tmp, ignore_errors=True)


class Shapes(Base):
    def test_each_shape_writes_its_words(self):
        cases = {
            "sphere": ({"sphere": 2, "inner": 1}, P["KS_SHAPE_SPHERE"], (2, 1, 0)),
            "shell": ({"shell": 3}, P["KS_SHAPE_SPHERE"], (3, 3, 0)),
            "hemi": ({"hemisphere": 2}, P["KS_SHAPE_HEMISPHERE"], (2, 0, 0)),
            "box": ({"box": [2, 4, 6]}, P["KS_SHAPE_BOX"], (1, 2, 3)),
            "disc": ({"disc": 2}, P["KS_SHAPE_DISC"], (2, 0, 0)),
            "ring": ({"ring": 2}, P["KS_SHAPE_DISC"], (2, 2, 0)),
            "line": ({"line": 5}, P["KS_SHAPE_LINE"], (5, 0, 0)),
            "point": ("point", P["KS_SHAPE_POINT"], (0, 0, 0)),
        }
        m = Mod(self.tmp, "shapes", {k: {"particles": [sprite(shape=s, spread="outward")]} for k, (s, _, _) in cases.items()})
        c = cook(m, tmp=self.tmp)
        for name, (_, kind, size) in cases.items():
            _, b = block_words(c, name)
            self.assertEqual(u32(b, "KS_SHAPE"), kind, name)
            self.assertEqual((f32(b, "KS_SHAPE_A"), f32(b, "KS_SHAPE_B"), f32(b, "KS_SHAPE_C")), size, name)
            self.assertEqual(u32(b, "KS_SPREAD_KIND"), P["KS_SPREAD_OUTWARD"], name)
            self.assertEqual(u32(b, "KS_VERSION"), P["KILN_VFX_ABI"])

    def test_spawn_radius_is_a_sphere(self):
        c = cook(Mod(self.tmp, "r", {"a": {"particles": [sprite(spawnRadius=1.5)]}}), tmp=self.tmp)
        _, b = block_words(c, "a")
        self.assertEqual((u32(b, "KS_SHAPE"), f32(b, "KS_SHAPE_A"), f32(b, "KS_SPAWN_RADIUS")), (P["KS_SHAPE_SPHERE"], 1.5, 1.5))

    def test_mistakes_by_field(self):
        bad = {
            "both": sprite(spawnRadius=1, shape={"sphere": 1}),
            "two": sprite(shape={"sphere": 1, "box": [1, 1, 1]}),
            "inner": sprite(shape={"disc": 1, "inner": 2}),
            "unknown": sprite(shape={"cube": 1}),
            "stretch": sprite(stretch=1),
            "flat": sprite(align="velocity", mesh="quad-xz"),
            "lies": sprite(align="ground", mesh="quad-xz"),
            "faces": sprite(align="across", faceCamera=True),
            "spins": sprite(align="ground", spinAxis=[0, 1, 0]),
            "axis": sprite(align="ground", alignAxis=[0, 1, 0]),
            "nowhere": sprite(align="across", alignAxis=[0, 0, 0]),
        }
        c = cook(Mod(self.tmp, "bad", {k: {"particles": [v]} for k, v in bad.items()}), tmp=self.tmp, ok=(1,))
        text = "\n".join(c.report["errors"])
        for name, field in (("both", "shape"), ("two", "shape"), ("inner", "shape.inner"), ("unknown", "shape"), ("stretch", "stretch"), ("flat", "align"), ("lies", "mesh"),
                            ("faces", "faceCamera"), ("spins", "spinAxis"), ("axis", "alignAxis"), ("nowhere", "alignAxis")):
            self.assertIn(f"vfx.{name}.particles[0].{field}", text)
        self.assertEqual(c.blocks(), {})


class Stretch(Base):
    def test_flag_and_length(self):
        c = cook(Mod(self.tmp, "s", {"a": {"particles": [sprite(align="velocity", stretch=0.2)]}}), tmp=self.tmp)
        _, b = block_words(c, "a")
        self.assertEqual(u32(b, "KS_FLAGS"), P["KS_FLAG_FACE_CAMERA"] | P["KS_FLAG_ALIGN_VELOCITY"])
        self.assertAlmostEqual(f32(b, "KS_STRETCH"), 0.2, 6)


class Align(Base):
    def test_ground_and_across(self):
        c = cook(Mod(self.tmp, "al", {"ground": {"particles": [sprite(align="ground")]},
                                      "across": {"particles": [sprite(align="across")]},
                                      "axis": {"particles": [sprite(align="across", alignAxis=[0, 0, 4])]},
                                      "plain": {"particles": [sprite()]}}), tmp=self.tmp)
        words = {}
        for name in ("ground", "across", "axis", "plain"):
            _, b = block_words(c, name)
            words[name] = (u32(b, "KS_FLAGS"), len(b), b)
        self.assertEqual(words["ground"][0], P["KS_FLAG_ALIGN_GROUND"])
        self.assertEqual(words["across"][0], P["KS_FLAG_ALIGN_ACROSS"])
        self.assertEqual(words["axis"][0], P["KS_FLAG_ALIGN_ACROSS"] | P["KS_FLAG_SPIN_AXIS"])
        self.assertEqual(words["plain"][0], P["KS_FLAG_FACE_CAMERA"])
        self.assertAlmostEqual(struct.unpack_from("<f", words["axis"][2], P["KS_SPIN_AXIS"] + 8)[0], 1.0, 6)
        self.assertEqual(words["axis"][1] - words["plain"][1], P["KS_SPIN_BLOCK_SIZE"] - P["KS_BLOCK_SIZE"])


class ModProp(Base):
    def test_a_mods_own_prop_is_a_particle_model(self):
        c = cook(Mod(self.tmp, "mp", {"shards": {"particles": [
            {"burst": 8, "lifetime": 2, "model": "prop:mp.shard.prop", "size": [1, 1, 1, 0], "color": "#80c0ff"}]}}), tmp=self.tmp)
        self.assertEqual(c.report["errors"], [])
        self.assertIn("shards", c.blocks())


class Parameters(Base):
    def test_every_vfx_describes_the_same_parameters(self):
        c = cook(Mod(self.tmp, "p", {"a": {"particles": [sprite()]}, "b": {"light": {"color": "#ff0000"}}}), tmp=self.tmp)
        for name in ("a", "b"):
            v = c.decoded(c.blocks()[name]["guid"], "keen::VfxResource")
            self.assertEqual(checks._check_kiln(v), [])
            names = [p["dataRange"]["start"] for p in v["parameters"]]
            self.assertEqual(names, [P["KX_COLOR"], P["KX_SIZE"], P["KX_SPEED"], P["KX_BRIGHTNESS"], P["KX_COUNT"], P["KX_AGE"]]
                             + [P["KX_NUMBERS"] + 4 * i for i in range(P["KX_NUMBER_COUNT"])])
            self.assertEqual(v["defaultParameterData"]["data"][5:14], [0] * 9)
            self.assertEqual(v["defaultParameterData"]["data"][15], 0x4E4C494B)


class ModModule(Base):
    def module(self):
        return (SAMPLE / "shaders/build/swirl.spv").read_bytes()

    def mod(self, legacy=None, shader="shaders/build/swirl.spv", files=None, name="m"):
        m = Mod(self.tmp, name, {"a": {"particles": [sprite(shader={"file": shader, "constants": [1, 2, 3]})]}, "plain": {"particles": [sprite()]}},
                files=files if files is not None else {"shaders/build/swirl.spv": self.module()})
        if legacy is not None:
            path = m.dir / "kiln.mod.json"
            path.write_text(json.dumps({**json.loads(path.read_text()), **legacy}))
        return m

    def entry_code(self, c, name):
        v = c.decoded(c.blocks()[name]["guid"], "keen::VfxResource")
        h = v["particles"][1]["strippedCode"]["hash"]
        return (h["size"], h["hash0"], h["hash1"], h["hash2"])

    def test_linked_and_served_never_the_mods_bytes(self):
        c = cook(self.mod(), tmp=self.tmp)
        self.assertEqual(c.report["modModules"], 1)
        code = self.entry_code(c, "a")
        self.assertNotEqual(code, self.entry_code(c, "plain"))
        served = c.blob(dict(zip(("size", "hash0", "hash1", "hash2"), code)))
        self.assertNotEqual(served, self.module())
        self.assertGreater(len(served), len(self.module()))
        self.assertTrue(any("hooks update, draw linked into Kiln's sprite" in n for n in c.report["notes"]), c.report["notes"])
        # what is served is what shader link writes
        out = Path(self.tmp) / "linked.spv"
        run("shader", "link", SAMPLE / "shaders/build/swirl.spv", "--out", out)
        self.assertEqual(served, out.read_bytes())
        _, b = block_words(c, "a")
        self.assertEqual([struct.unpack_from("<f", b, P["KS_USER"] + 4 * i)[0] for i in range(4)], [1, 2, 3, 0])

    def falls_back(self, c, why):
        self.assertEqual(c.report["modModules"], 0)
        self.assertEqual(self.entry_code(c, "a"), self.entry_code(c, "plain"))
        self.assertTrue(any(why in w and "Kiln's own sprite draws this particle instead" in w for w in c.report["warnings"]), c.report["warnings"])

    def test_legacy_manifest_flags_do_not_change_linking(self):
        for key in ("advanced", "native"):
            for value in (False, True):
                with self.subTest(key=key, value=value):
                    mod = self.mod(legacy={key: value}, name=f"{key}-{int(value)}")
                    self.assertEqual(cook(mod, tmp=self.tmp).report["modModules"], 1)

    def test_missing_falls_back(self):
        self.falls_back(cook(self.mod(files={}), tmp=self.tmp), "can't read it")

    def test_unstamped_falls_back(self):
        self.falls_back(cook(self.mod(files={"shaders/build/swirl.spv": (SAMPLE / "shaders/build/broken.spv").read_bytes()}), tmp=self.tmp), "no Kiln hook stamp")

    def test_other_hook_abi_falls_back(self):
        code = re.sub(rb"kiln-vfx-hooks-\d", b"kiln-vfx-hooks-9", self.module())
        self.falls_back(cook(self.mod(files={"shaders/build/swirl.spv": code}), tmp=self.tmp), "built for hook ABI 9")

    def test_an_old_whole_module_falls_back_with_a_rebuild_hint(self):
        old = bytearray((REPO / "native/services/vfx/shaders/build/kiln_sprite.spv").read_bytes())
        from test_shader_safety import stamped
        self.falls_back(cook(self.mod(files={"shaders/build/swirl.spv": stamped(bytes(old), "kiln-vfx-abi-2")}), tmp=self.tmp), "rebuild it")

    def test_garbage_falls_back(self):
        self.falls_back(cook(self.mod(files={"shaders/build/swirl.spv": b"\x03\x02\x23\x07" + b"\0" * 64}), tmp=self.tmp), "Kiln's own sprite")

    def test_outside_the_folder_falls_back(self):
        self.falls_back(cook(self.mod(shader="../x/swirl.spv"), tmp=self.tmp), "inside the mod's folder")

    def test_check_command(self):
        p = run("shader", "check", SAMPLE / "shaders/build/swirl.spv", SAMPLE / "shaders/build/broken.spv", ok=(1,))
        r = json.loads(p.stdout)
        self.assertEqual([x["ok"] for x in r], [True, False])
        self.assertEqual(r[0]["abi"], "1")   # the sample's committed module is of hook ABI 1, and links as it is
        self.assertEqual(r[0]["hooks"], ["update", "draw"])
        self.assertLessEqual(r[0]["cost"], r[0]["budget"])

    @unittest.skipUnless(shutil.which("glslangValidator"), "glslangValidator not installed")
    def test_build_command_stamps_links_and_refuses_a_buffer(self):
        mod = Path(self.tmp) / "src"
        (mod / "shaders").mkdir(parents=True)
        (mod / "shaders" / "good.hlsl").write_text('#include "kiln_hooks.hlsl"\n'
                                                  'void up(inout KilnSprite s, KilnContext c) { s.velocity.y += c.user0.x * c.dt; }\n'
                                                  '#define KILN_UPDATE up\n#include "kiln_hooks_main.hlsl"\n')
        # the old kit's names still build a hook module
        (mod / "shaders" / "old.hlsl").write_text('#include "kiln_particle.hlsl"\n'
                                                 'void up(inout KilnSprite s, KilnContext c) { s.aux += 1.0f; }\n'
                                                 '#define KILN_UPDATE up\n#include "kiln_particle_main.hlsl"\n')
        (mod / "shaders" / "reach.hlsl").write_text('#include "kiln_hooks.hlsl"\n'
                                                   '[[vk::binding(42, 1)]] RWByteAddressBuffer g_state;\n'
                                                   'void up(inout KilnSprite s, KilnContext c) { g_state.Store(0, 1u); }\n'
                                                   '#define KILN_UPDATE up\n#include "kiln_hooks_main.hlsl"\n')
        # a hook that reads what 33.28 added is a module of hook ABI 2; the others stay ABI 1, which older Kilns link
        (mod / "shaders" / "eye.hlsl").write_text('#include "kiln_hooks.hlsl"\n'
                                                 'void up(inout KilnSprite s, KilnContext c) { s.velocity += c.cameraForward * c.dt; }\n'
                                                 '#define KILN_UPDATE up\n#include "kiln_hooks_main.hlsl"\n')
        # what it reads counts wherever it is written: in a helper, behind a macro
        (mod / "shaders" / "helper.hlsl").write_text('#include "kiln_hooks.hlsl"\n'
                                                    'float strength(KilnContext c) { return c.numbers1.w; }\n'
                                                    'float3 push(KilnContext c) { return c.wind * strength(c); }\n'
                                                    'void up(inout KilnSprite s, KilnContext c) { s.velocity += push(c); }\n'
                                                    '#define KILN_UPDATE up\n#include "kiln_hooks_main.hlsl"\n')
        (mod / "shaders" / "macro.hlsl").write_text('#include "kiln_hooks.hlsl"\n'
                                                   '#define ORDER(ctx) ((float)(ctx).index)\n'
                                                   'void up(inout KilnSprite s, KilnContext c) { KilnContext mine = c; s.aux = ORDER(mine); }\n'
                                                   '#define KILN_UPDATE up\n#include "kiln_hooks_main.hlsl"\n')
        # names like the new ones that are the hook's own are nothing new
        (mod / "shaders" / "own.hlsl").write_text('#include "kiln_hooks.hlsl"\n'
                                                 'struct Mine { uint index; float4 numbers0; };\n'
                                                 'void up(inout KilnSprite s, KilnContext c) { Mine m; m.index = 2u; m.numbers0 = c.user0; s.aux = m.index * m.numbers0.x; }\n'
                                                 '#define KILN_UPDATE up\n#include "kiln_hooks_main.hlsl"\n')
        p = run("shader", "build", "--mod", mod, "--linked", ok=(1,))
        r = {Path(x["source"]).name: x for x in json.loads(p.stdout)}
        self.assertTrue(r["good.hlsl"]["ok"], r)
        self.assertTrue(r["old.hlsl"]["ok"], r)
        self.assertIn(r["good.hlsl"]["validated"], ("spirv-val passed", "spirv-val not installed"))
        self.assertFalse(r["reach.hlsl"]["ok"])
        self.assertRegex(r["reach.hlsl"]["problem"], "storage class|outside what a hook module may use")
        good = (mod / "shaders/build/good.spv").read_bytes()
        self.assertIn(b"kiln-vfx-hooks-1", good)
        self.assertNotIn(b"cameraForward", good)   # KilnContext as 33.27 had it
        self.assertNotIn("note", r["good.hlsl"])
        self.assertTrue(r["eye.hlsl"]["ok"], r)
        self.assertIn(b"kiln-vfx-hooks-2", (mod / "shaders/build/eye.spv").read_bytes())
        self.assertIn("reads cameraForward,", r["eye.hlsl"]["note"])
        self.assertIn(">=0.2.0-dev.33.28", r["eye.hlsl"]["note"])
        for name, reads in (("helper", "numbers1"), ("macro", "index")):
            self.assertTrue(r[f"{name}.hlsl"]["ok"], r)
            self.assertIn(b"kiln-vfx-hooks-2", (mod / f"shaders/build/{name}.spv").read_bytes())
            self.assertIn(f"reads {reads},", r[f"{name}.hlsl"]["note"])
        self.assertTrue(r["own.hlsl"]["ok"], r)
        self.assertIn(b"kiln-vfx-hooks-1", (mod / "shaders/build/own.spv").read_bytes())
        self.assertNotIn("note", r["own.hlsl"])
        self.assertEqual(list((mod / "shaders/build").glob("*.tmp")), [])
        self.assertTrue((mod / "shaders/build/good.linked.spv").exists())

    def test_sample_cooks(self):
        c = cook(SAMPLE, tmp=self.tmp)
        self.assertEqual(c.report["modModules"], 1)
        self.assertEqual(set(c.blocks()), {"swirl", "swirl_plain", "swirl_broken"})
        self.assertTrue(any("swirl_broken" in w and "no Kiln hook stamp" in w for w in c.report["warnings"]))


class ReplacingMaterial(Base):
    GAME = "39745562-5d58-4749-bc64-582e5630324a"   # npc_props_workbench00

    def mod(self, materials, name="rep"):
        m = Mod(self.tmp, name, {}, files={"t.png": png(16, 16)})
        (m.dir / "blocks" / "b.json").write_text(json.dumps({"format": 1, "materials": materials}))
        return m

    def test_built_under_the_game_guid_and_served_as_an_override_of_its_mod(self):
        c = cook(self.mod({"bench": {"replaces": self.GAME, "albedo": "t.png"}, "own": {"albedo": "t.png"}}), tmp=self.tmp)
        mats = {m["name"]: m for m in c.report["materials"]}
        self.assertEqual(mats["bench"]["guid"], self.GAME)
        self.assertTrue(mats["bench"]["replaces"])
        self.assertNotIn("replaces", mats["own"])
        modes = {e["guid"]: e["mode"] for e in c.manifest["entries"] if e["kind"] == "resource"}
        self.assertEqual(modes[self.GAME], "override")
        self.assertEqual(modes[mats["own"]["guid"]], "new")
        # served under the mod (kiln.vfx gives it an owner of that mod's), never under the service
        served = {r["guid"]: r for r in c.report["served"]["resources"]}
        self.assertEqual(served[self.GAME]["mod"], "rep")
        self.assertNotIn("mod", served[mats["own"]["guid"]])
        # a replacement takes the game material's own slot
        self.assertEqual(c.report["budget"]["materials"]["mods"], 1)
        v = c.decoded(self.GAME, "keen::RenderMaterialResource")
        self.assertEqual([i["texture"]["content"]["bundleId"] for i in v["images"]][0], 0x39745562)

    def test_two_mods_replacing_one_material_first_in_load_order_draws_second_stands_by(self):
        a = self.mod({"bench": {"replaces": self.GAME, "albedo": "t.png", "tint": "#ff0000"}}, name="first")
        b = self.mod({"bench": {"replaces": self.GAME, "albedo": "t.png", "tint": "#0000ff"}}, name="second")
        c = cook(a, b, tmp=self.tmp)
        overrides = [e for e in c.manifest["entries"] if e.get("mode") == "override"]
        self.assertEqual(len(overrides), 1)
        self.assertEqual(c.report["served"]["resources"][[r["guid"] for r in c.report["served"]["resources"]].index(self.GAME)]["mod"], "first")
        self.assertEqual([(s["mod"], s["guid"]) for s in c.report["served"]["standby"]], [("second", self.GAME)])
        self.assertTrue(any("second: material bench" in w and "stands by" in w for w in c.report["warnings"]), c.report["warnings"])
        # the other order: the other one draws (deterministic by load order)
        c = cook(b, a, tmp=self.tmp)
        self.assertEqual([s["mod"] for s in c.report["served"]["standby"]], ["first"])

    def test_an_unknown_guid_cooks_and_is_left_to_the_game(self):
        # Offline without a game-key callback the builder cannot know the game's materials; kiln.vfx checks original KFC keys at boot
        # and refuses unknown targets before handing anything to kiln.assets. The block still builds under that GUID.
        c = cook(self.mod({"x": {"replaces": "00000000-0000-0000-0000-000000000001", "albedo": "t.png"}}), tmp=self.tmp)
        self.assertEqual(c.report["materials"][0]["guid"], "00000000-0000-0000-0000-000000000001")

    def test_mistakes_name_the_replaces_field(self):
        c = cook(self.mod({"a": {"replaces": "workbench"}, "b": {"replaces": self.GAME, "was": "x"},
                           "c": {"replaces": self.GAME}, "d": {"replaces": self.GAME}}), tmp=self.tmp, ok=(1,))
        text = "\n".join(c.report["errors"])
        self.assertIn("materials.a.replaces", text)
        self.assertIn("materials.b.replaces", text)
        self.assertIn("another block of this mod replaces the same game material", text)


class ParameterCapacity(Base):
    def test_derived_capacity_and_timing_allow_the_maximum_count_factor(self):
        from test_vfxcook import World, entries_of, patched
        c = cook(Mod(self.tmp, "count", {"a": {"particles": [sprite(burst=8)]}}), tmp=self.tmp)
        v = c.decoded(c.blocks()["a"]["guid"], "keen::VfxResource")
        self.assertEqual(v["particles"][1]["maxCount"], 128)
        self.assertAlmostEqual(c.blocks()["a"]["stopAfterSeconds"], 0.001 + 2 / 60 + 0.5, 5)
        w = World(entries_of(c, v), resource=patched(v))
        w.set_play(count=16)
        for _ in range(2):
            w.tick()
            w.check()
        self.assertEqual(len(w.draws()), 128)

    def test_explicit_max_count_remains_a_hard_limit(self):
        c = cook(Mod(self.tmp, "limit", {"a": {"particles": [sprite(maxCount=12)]}}), tmp=self.tmp)
        v = c.decoded(c.blocks()["a"]["guid"], "keen::VfxResource")
        self.assertEqual(v["particles"][1]["maxCount"], 12)


if __name__ == "__main__":
    unittest.main()
