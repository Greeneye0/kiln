#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""A transparent material's own surface hook: built with kiln-vfxcook surface build, verified and linked by the cook into Kiln's surface
module (cook/spvlink.cpp), then run on the CPU through spvsim at that module's test entry, one probe (a Grid record, world X/Z and its
footprint) per call.

    python3 tools/vfxcook/tests/test_surface.py -v

Needs glslangValidator (skipped without it); spirv-val checks the linked modules when it is installed (KILN_REQUIRE_SPIRV_VAL=1 makes it
required). What it shows: a hook module holds one stamped function and no resource; the cook links every material's hook once per distinct
module into one switch over the start's tags; kiln_surface_dispatch draws only for the exact record the cook wrote (a changed word, the stock
record or an unknown tag misses); each case gets its own tint and constants; and hostile hooks (endless loops, wild indices, NaN, huge
values) end and give a blendable colour. With KILN_GAME (a game folder, read only) the graft kiln.ui asks kiln.vfx for
(kiln.internal.vfx.surface, cook/spvlink.cpp graft_grid_surface) runs on the game's own Grid fragment shader: it keeps every one of the game's
instructions, the colour's two uses (the alpha test and the store) take the dispatch's choice, and the result passes spirv-val; another
fragment shader is "not_grid", and shapes the graft doesn't know (a second store, an older SPIR-V) are refused, so kiln.ui leaves them as
they are. What it can't show: a GPU running the grafted shader (grid_gpu.py does), the driver of a player, or anything drawn in the game.
"""
import json
import math
import os
import shutil
import struct
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
REPO = HERE.parents[2]
sys.path.insert(0, str(REPO / "native" / "services" / "vfx" / "shaders" / "test"))

from spvsim import Buffer, Sim, f2u, u2f  # noqa: E402
from test_material import MatMod  # noqa: E402
from test_vfxcook import cook, run  # noqa: E402

HAVE_GLSLANG = shutil.which("glslangValidator") is not None
HAVE_SPIRV_VAL = shutil.which("spirv-val") is not None
ABI = 1  # KILN_SURFACE_ABI
PROBE = 96  # bytes per probe of the test entry

KIT = '#include "kiln_surface.hlsl"\n'
MAIN = '#include "kiln_surface_main.hlsl"\n'
# Lines every c0.x metres, c0.y wide, in the tint; nothing between them.
STRIPES = KIT + "float4 stripes(KilnSurface s) { return float4(s.tint, kiln_grid(s, s.c0.x, s.c0.y)); }\n#define KILN_SURFACE stripes\n" + MAIN
# The tint times c0.y at alpha c0.x.
SOLID = KIT + "float4 solid(KilnSurface s) { return float4(s.tint * s.c0.y, s.c0.x); }\n#define KILN_SURFACE solid\n" + MAIN
# c0.x picks what goes wrong: 1 a loop that never ends on its own, 2 NaN, 3 values out of range, else an index of c0.y into a 4-array.
HOSTILE = KIT + """
float4 hostile(KilnSurface s)
{
    if (s.c0.x == 1.0f) { float x = 0.0f; [loop] while (x > -1.0f) { x += 1.0f; } return float4(x, 0.0f, 0.0f, 1.0f); }
    if (s.c0.x == 2.0f) return float4(1.0f, 1.0f, 1.0f, 1.0f) * asfloat(0x7fc00000u);
    if (s.c0.x == 3.0f) return float4(-1.0f, 1e30f, 0.5f, 7.0f);
    float a[4] = {1.0f, 2.0f, 3.0f, 4.0f};
    int i = (int)s.c0.y;
    return float4(s.tint, a[i] * 0.25f);
}
#define KILN_SURFACE hostile
""" + MAIN


def build(sources):
    """{name: HLSL} -> {name: (bytes or None, report)}, through kiln-vfxcook surface build in a temp mod."""
    with tempfile.TemporaryDirectory() as d:
        src = Path(d) / "surfaces"
        src.mkdir()
        for name, text in sources.items():
            (src / f"{name}.hlsl").write_text(text)
        p = run("surface", "build", "--mod", d, ok=(0, 1))
        got = {}
        for r in json.loads(p.stdout):
            name = Path(r["source"]).stem
            spv = src / "build" / f"{name}.spv"
            got[name] = (spv.read_bytes() if spv.exists() and r.get("ok") else None, r)
        return got


def check(path, kind="surface"):
    p = run(kind, "check", path, ok=(0, 1))
    return json.loads(p.stdout)[0]


def without_stamp(code, replace=None):
    """The module with its Kiln stamp dropped, or its text replaced."""
    w = list(struct.unpack(f"<{len(code) // 4}I", code))
    out, i = w[:5], 5
    while i < len(w):
        op, wc = w[i] & 0xFFFF, w[i] >> 16
        text = struct.pack(f"<{wc - 1}I", *w[i + 1:i + wc]).split(b"\0")[0] if op == 4 else b""
        if op == 4 and text.startswith(b"kiln-vfx-surface-"):
            if replace is not None:
                b = replace.encode() + b"\0"
                b += b"\0" * (-len(b) % 4)
                out += [(1 + len(b) // 4) << 16 | 4, *struct.unpack(f"<{len(b) // 4}I", b)]
        else:
            out += w[i:i + wc]
        i += wc
    return struct.pack(f"<{len(out)}I", *out)


def floats(words):
    return [u2f(x) for x in words]


GRID_PIPELINE = "GridRfx_Transparent_GpuCulling2_Instanced"
_GAME_FS = []


def game_fragment_shaders():
    """(the Grid pass's fragment shader, another pipeline's) from the game folder in KILN_GAME, read only; None without it."""
    if not os.environ.get("KILN_GAME"):
        return None
    if not _GAME_FS:
        import gpu  # native/services/vfx/shaders/test: reads renderer.gpc through tools/kfc
        g = gpu.GpcLayouts()
        r = g.gpc["renderer/renderer.gpc"]
        grid = next(x for x in r["rasterPipelines"] if x["name"] == GRID_PIPELINE)
        other = next(x for x in r["rasterPipelines"]
                     if x["name"] != GRID_PIPELINE and (x.get("fsShaderCode") or {}).get("variants")
                     and g.module("renderer/renderer.gpc", x["fsShaderCode"]) != g.module("renderer/renderer.gpc", grid["fsShaderCode"]))
        _GAME_FS.extend([g.module("renderer/renderer.gpc", grid["fsShaderCode"]), g.module("renderer/renderer.gpc", other["fsShaderCode"])])
    return tuple(_GAME_FS)


def instructions(code):
    """[(opcode, operand words...)] of a SPIR-V module, after its header."""
    w = struct.unpack(f"<{len(code) // 4}I", code)
    out, i = [], 5
    while i < len(w):
        wc = w[i] >> 16
        out.append((w[i] & 0xFFFF, *w[i + 1:i + wc]))
        i += wc
    return out


def graft(fs, surface):
    """kiln-vfxcook surface graft: (its report, the grafted bytes or None)."""
    with tempfile.TemporaryDirectory() as d:
        a, b, out = Path(d) / "fs.spv", Path(d) / "surface.spv", Path(d) / "grafted.spv"
        a.write_bytes(fs)
        b.write_bytes(surface)
        p = run("surface", "graft", a, b, "--out", out, ok=(0, 1))
        r = json.loads(p.stdout)
        r["rc"] = p.returncode
        return r, (out.read_bytes() if out.exists() else None)


# The colour is the first of two phis. A select between them breaks a valid fragment shader.
GRID_PHI = """
OpCapability Shader
OpMemoryModel Logical GLSL450
OpEntryPoint Fragment %main "fs_main" %index %xz %out %grid
OpExecutionMode %main OriginUpperLeft
OpDecorate %index Flat
OpDecorate %index Location 0
OpDecorate %xz Location 1
OpDecorate %out Location 0
OpDecorate %grid DescriptorSet 2
OpDecorate %grid Binding 0
OpDecorate %block Block
OpMemberDecorate %block 0 Offset 0
OpDecorate %array ArrayStride 40
OpMemberDecorate %record 0 Offset 0
OpMemberDecorate %record 1 Offset 4
OpMemberDecorate %record 2 Offset 8
OpMemberDecorate %record 3 Offset 24
%void = OpTypeVoid
%fn = OpTypeFunction %void
%bool = OpTypeBool
%uint = OpTypeInt 32 0
%zero = OpConstant %uint 0
%float = OpTypeFloat 32
%v2 = OpTypeVector %float 2
%v4 = OpTypeVector %float 4
%record = OpTypeStruct %float %float %v4 %v4
%array = OpTypeRuntimeArray %record
%block = OpTypeStruct %array
%ptr = OpTypePointer StorageBuffer %record
%buffer = OpTypePointer StorageBuffer %block
%in0 = OpTypePointer Input %uint
%in1 = OpTypePointer Input %v2
%output = OpTypePointer Output %v4
%index = OpVariable %in0 Input
%xz = OpVariable %in1 Input
%out = OpVariable %output Output
%grid = OpVariable %buffer StorageBuffer
%main = OpFunction %void None %fn
%start = OpLabel
%i = OpLoad %uint %index
%world = OpLoad %v2 %xz
%p = OpAccessChain %ptr %grid %zero %i
%value = OpLoad %record %p
%a = OpCompositeExtract %v4 %value 2
%b = OpCompositeExtract %v4 %value 3
%hit = OpIEqual %bool %i %zero
OpSelectionMerge %end None
OpBranchConditional %hit %then %end
%then = OpLabel
OpBranch %end
%end = OpLabel
%colour = OpPhi %v4 %a %start %b %then
%other = OpPhi %uint %i %start %zero %then
OpStore %out %colour
OpReturn
OpFunctionEnd
"""


class Probe:
    """The linked surface module at its test entry: dispatch(record, xz, footprint) -> (hit, colour)."""

    def __init__(self, code):
        self.sim = Sim(code)

    def __call__(self, record, xz=(0.0, 0.0), footprint=(0.01, 0.01)):
        buf = Buffer("kiln_surface_probes", PROBE)
        for k, x in enumerate(record):
            buf.put_u32(4 * k, x)
        for k, x in enumerate((*xz, *footprint)):
            buf.put_f32(40 + 4 * k, x)
        self.sim.run({(0, 0): buf}, Buffer("pc", 16), 0)
        return buf.u32(80) == 1, [buf.f32(64 + 4 * k) for k in range(4)]


@unittest.skipUnless(HAVE_GLSLANG, "needs glslangValidator")
class Kit(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.built = build({"stripes": STRIPES, "solid": SOLID, "hostile": HOSTILE})

    def test_a_hook_module_is_stamped_and_links(self):
        for name in ("stripes", "solid", "hostile"):
            code, r = self.built[name]
            self.assertTrue(r["ok"], r)
            self.assertIn(b"kiln-vfx-surface-%d" % ABI, code)
            self.assertEqual(r["abi"], str(ABI))
            self.assertGreater(r["linkedBytes"], len(code) // 4)
            if HAVE_SPIRV_VAL or os.environ.get("KILN_REQUIRE_SPIRV_VAL") == "1":
                self.assertEqual(r.get("validated"), "spirv-val passed", r)

    def test_loops_and_indices_are_counted(self):
        _, r = self.built["hostile"]
        self.assertEqual(r["loops"], 1)
        self.assertGreater(r["loopCap"], 0)
        self.assertGreaterEqual(r["clampedIndices"], 1)
        self.assertLessEqual(r["cost"] * r["loopCap"], r["budget"])

    def test_the_guides_example_builds(self):
        text = (REPO / "docs" / "kiln" / "modding" / "materials.md").read_text()
        example = text.split("```hlsl\n", 1)[1].split("```", 1)[0]
        code, r = build({"veil": example})["veil"]
        self.assertTrue(r["ok"], r)

    def test_refused(self):
        bad = build({
            "buffer": "RWByteAddressBuffer leak : register(u0);\n" + KIT +
                      "float4 f(KilnSurface s) { leak.Store(0, 1u); return float4(s.tint, 1.0f); }\n#define KILN_SURFACE f\n" + MAIN,
            "signature": "float4 kiln_surface_hook(float4 v) { return v; }\n"
                         "[numthreads(32, 1, 1)] void cs_main() { float4 c = kiln_surface_hook(float4(0.0f, 0.0f, 0.0f, 0.0f)); }\n",
            "nohook": "[numthreads(32, 1, 1)] void cs_main() { }\n",
            "recursion": KIT + "float g(float x);\nfloat h(float x) { return x > 1.0f ? g(x - 1.0f) : x; }\nfloat g(float x) { return h(x); }\n"
                         "float4 f(KilnSurface s) { return float4(s.tint, h(s.c0.x)); }\n#define KILN_SURFACE f\n" + MAIN,
        })
        self.assertFalse(bad["buffer"][1]["ok"])
        self.assertIn("is outside what a hook module may use", bad["buffer"][1]["problem"])  # its buffer's runtime array type
        self.assertIn("kiln_surface_hook() has another signature than Kiln's (built against another kiln_surface.hlsl?)", bad["signature"][1]["problem"])
        self.assertIn("defines no kiln_surface_hook", bad["nohook"][1]["problem"])
        self.assertFalse(bad["recursion"][1]["ok"])

    def test_stamps_say_which_kit(self):
        code, _ = self.built["solid"]
        with tempfile.TemporaryDirectory() as d:
            for name, data, want in (
                    ("none.spv", without_stamp(code), "has no Kiln surface stamp: build it with kiln-vfxcook surface build"),
                    ("old.spv", without_stamp(code, "kiln-vfx-surface-9"), f"was built for surface ABI 9, and this Kiln has surface ABI {ABI}"),
                    ("particle.spv", without_stamp(code, "kiln-vfx-hooks-1"), "is a particle hook module")):
                (Path(d) / name).write_bytes(data)
                self.assertIn(want, check(Path(d) / name)["problem"])
            (Path(d) / "surface.spv").write_bytes(code)
            self.assertIn("is a transparent material's surface hook", check(Path(d) / "surface.spv", "shader")["problem"])


@unittest.skipUnless(HAVE_GLSLANG, "needs glslangValidator")
class Cooked(unittest.TestCase):
    """Three mods: a two stripes materials sharing one hook, b one solid, c a hook that fails its checks (the stock grid instead)."""

    @classmethod
    def setUpClass(cls):
        cls.tmp = Path(tempfile.mkdtemp(prefix="kiln-surface-"))
        built = build({"stripes": STRIPES, "solid": SOLID, "hostile": HOSTILE})
        cls.hooks = {k: v[0] for k, v in built.items()}
        t = lambda tint, shader, constants: {"kind": "transparent", "tint": tint, "shader": f"surfaces/build/{shader}.spv", "shaderConstants": constants}
        mods = [
            MatMod(cls.tmp, "a", {"warm": t("#ff8040", "stripes", [1.0, 0.1]), "cold": t("#2080ff", "stripes", [2.0, 0.2])},
                   files={"surfaces/build/stripes.spv": cls.hooks["stripes"]}),
            MatMod(cls.tmp, "b", {"pane": t("#80ff80", "solid", [0.25, 2.0])}, files={"surfaces/build/solid.spv": cls.hooks["solid"]}),
            MatMod(cls.tmp, "c", {"old": t("#ffffff", "old", [])}, files={"surfaces/build/old.spv": without_stamp(cls.hooks["solid"])}),
            MatMod(cls.tmp, "d", {f"h{k}": t("#ffffff", "hostile", [float(k), c]) for k, c in ((1, 0.0), (2, 0.0), (3, 0.0), (4, 1e9), (5, -5.0))},
                   files={"surfaces/build/hostile.spv": cls.hooks["hostile"]}),
        ]
        cls.c = cook(*mods, tmp=cls.tmp)
        cls.mats = {(m["mod"], m["name"]): m for m in cls.c.report["materials"]}
        cls.code = (cls.c.out / "cooked" / "surface.spv").read_bytes()
        cls.probe = Probe(cls.code)

    @classmethod
    def tearDownClass(cls):
        shutil.rmtree(cls.tmp, ignore_errors=True)

    def record(self, mod, name):
        return list(self.mats[(mod, name)]["record"])

    def tint(self, mod, name):
        return [x / 0.5 for x in floats(self.record(mod, name)[2:5])]

    def test_one_module_one_copy_per_hook(self):
        s = self.c.report["surfaceModule"]
        self.assertEqual(s["cases"], 8)
        self.assertEqual(len(s["hooks"]), 3)  # stripes (two materials), solid, hostile (five)
        self.assertEqual(s["file"], "cooked/surface.spv")
        self.assertEqual(s["bytes"], len(self.code))
        self.assertEqual([self.mats[k]["hook"] for k in (("a", "warm"), ("a", "cold"), ("b", "pane"), ("c", "old"))], [True, True, True, False])
        # the hook that failed its checks: the material is still served and draws the stock grid in its tint
        self.assertTrue(any("materials.old.shader: surfaces/build/old.spv: has no Kiln surface stamp" in w and "the game's grid in its tint" in w
                            for w in self.c.report["warnings"]), self.c.report["warnings"])
        self.assertEqual(self.mats[("c", "old")]["effect"], "Grid")
        # Kiln's module, never the mod's bytes: nothing served names it
        self.assertNotIn("surface", json.dumps(self.c.manifest))

    @unittest.skipUnless(HAVE_SPIRV_VAL or os.environ.get("KILN_REQUIRE_SPIRV_VAL") == "1", "needs spirv-val")
    def test_the_linked_module_is_valid_spirv(self):
        p = subprocess.run(["spirv-val", "--target-env", "vulkan1.2", "--scalar-block-layout", str(self.c.out / "cooked" / "surface.spv")],
                           capture_output=True, text=True)
        self.assertEqual(p.returncode, 0, p.stdout + p.stderr)

    def test_stripes_draw_lines_in_each_materials_tint_and_spacing(self):
        for name, spacing in (("warm", 1.0), ("cold", 2.0)):
            tint = self.tint("a", name)
            hit, col = self.probe(self.record("a", name), xz=(spacing * 3, 0.37))
            self.assertTrue(hit)
            for got, want in zip(col, tint + [1.0]):
                self.assertAlmostEqual(got, want, places=5)
            hit, col = self.probe(self.record("a", name), xz=(spacing * 3 + spacing / 2, spacing / 2 + 0.01))
            self.assertTrue(hit)
            self.assertEqual(col, [0.0, 0.0, 0.0, 0.0])
        # cold's lines are 2 m apart: at x = 1 m warm draws a line and cold doesn't
        self.assertEqual(self.probe(self.record("a", "warm"), xz=(1.0, 0.37))[1][3], 1.0)
        self.assertEqual(self.probe(self.record("a", "cold"), xz=(1.0, 0.37))[1][3], 0.0)

    def test_solid_is_premultiplied_once(self):
        tint = self.tint("b", "pane")
        hit, col = self.probe(self.record("b", "pane"))
        self.assertTrue(hit)
        for got, want in zip(col, [x * 2.0 * 0.25 for x in tint] + [0.25]):
            self.assertAlmostEqual(got, want, places=5)

    def test_only_the_exact_record_draws(self):
        rec = self.record("b", "pane")
        self.assertTrue(self.probe(rec)[0])
        for k in range(10):
            changed = list(rec)
            changed[k] ^= 1 << 9  # a bit above the tag's: the record is no longer the cook's
            self.assertEqual(self.probe(changed), (False, [0.0, 0.0, 0.0, 0.0]), k)
        # the stock record (the building grid's sizes without a tag) and a tag no material has
        stock = [f2u(0.5), f2u(0.9)] + rec[2:]
        self.assertFalse(self.probe(stock)[0])
        unknown = list(rec)
        unknown[0] = (unknown[0] & ~0xFF) | 0xEE
        unknown[1] = (unknown[1] & ~0xFF) | 0x77
        self.assertFalse(self.probe(unknown)[0])
        # one material's tag with another's colours: a miss, not the first one's hook
        mixed = self.record("a", "warm")[:2] + rec[2:]
        self.assertFalse(self.probe(mixed)[0])

    def test_hostile_hooks_end_and_blend(self):
        loop_cap = self.c.report["surfaceModule"]["hooks"][2]["loopCap"]
        self.probe.sim.steps = 0
        hit, col = self.probe(self.record("d", "h1"))
        self.assertTrue(hit)
        self.assertTrue(0 < col[0] <= loop_cap and col[3] == 1.0, col)
        self.assertLess(self.probe.sim.steps, 20 * self.c.report["surfaceModule"]["hooks"][2]["cost"] * loop_cap + 10000)
        self.assertEqual(self.probe(self.record("d", "h2")), (True, [0.0, 0.0, 0.0, 0.0]))  # NaN: nothing drawn
        hit, col = self.probe(self.record("d", "h3"))  # (-1, 1e30, 0.5, 7): alpha 1, RGB 0..65504
        self.assertEqual(col, [0.0, 65504.0, 0.5, 1.0])
        for name in ("h4", "h5"):  # an index of 1e9 or -5 into a 4-array reads its last element
            hit, col = self.probe(self.record("d", name))
            self.assertEqual(col[3], 1.0, name)
        for name in ("h1", "h2", "h3", "h4", "h5"):
            self.assertTrue(all(math.isfinite(x) for x in self.probe(self.record("d", name))[1]))

    # ---- the graft into the game's Grid shader (what kiln.ui hands the driver)

    def test_the_surface_module_is_not_a_grid_shader(self):
        r, out = graft(self.code, self.code)
        self.assertEqual((r["verdict"], r["rc"], out), ("not_grid", 1, None), r)

    @unittest.skipUnless(shutil.which("spirv-as") and HAVE_SPIRV_VAL, "needs SPIRV-Tools")
    def test_final_graft_validates_phi_group_and_call_types(self):
        fs = subprocess.run(["spirv-as", "--target-env", "vulkan1.2", "-", "-o", "-"], input=GRID_PHI.encode(),
                            stdout=subprocess.PIPE, check=True).stdout
        subprocess.run(["spirv-val", "--target-env", "vulkan1.2", "--scalar-block-layout", "-"], input=fs, check=True)
        with self.subTest("a valid Grid variant"):
            r, out = graft(fs, self.code)
            self.assertEqual((r["verdict"], r["rc"], r.get("validated")), ("grafted", 0, "spirv-val passed"), r)
            self.assertTrue(out)
        # Leave ids and word counts intact but pass a pointer of the wrong type to kiln_surface_call.
        w = list(struct.unpack(f"<{len(self.code) // 4}I", self.code))
        i = 5
        while w[i] != (6 << 16 | 57):
            i += w[i] >> 16
        w[i + 5] = w[i + 4]
        with self.subTest("the consumer must refuse before handing the result to spirv-val"):
            r, out = graft(fs, struct.pack(f"<{len(w)}I", *w))
            self.assertEqual((r["verdict"], r["rc"], out is None), ("refused", 1, True), r)
            self.assertIn("call argument", r["why"])

    @unittest.skipUnless(os.environ.get("KILN_GAME"), "needs KILN_GAME (a game folder, read only)")
    def test_the_games_grid_shader_takes_the_hooks_and_keeps_its_own_code(self):
        fs, _ = game_fragment_shaders()
        r, out = graft(fs, self.code)
        self.assertEqual((r["verdict"], r["rc"]), ("grafted", 0), r)
        self.assertGreater(r["functions"], 1)
        if HAVE_SPIRV_VAL or os.environ.get("KILN_REQUIRE_SPIRV_VAL") == "1":
            self.assertIn("spirv-val passed", json.dumps(r), r)
        game, got = instructions(fs), instructions(out)
        out_var = next(i[2] for i in game if i[0] == 59 and i[3] == 3)  # OpVariable ... Output
        store = next(i for i in game if i[0] == 62 and i[1] == out_var)
        colour = store[2]
        selects = [i for i in got if i[0] == 169 and i[5] == colour]  # OpSelect %v4 %hit %hook %colour
        self.assertEqual(len(selects), 1, "one select between the hook's colour and the game's")
        chosen = selects[0][2]
        self.assertIn((62, out_var, chosen), got, "the store writes the chosen colour")
        kept = set(got)
        for i in game:
            if i[0] == 15:  # the entry point: its interface may grow (SPIR-V 1.4+ lists every global used)
                ep = next(x for x in got if x[0] == 15 and x[2] == i[2])
                self.assertTrue(set(i[3:]) <= set(ep[3:]), "the entry point keeps its name and interface")
                continue
            # every use of the colour now reads the chosen one (the colour's own definition stays as it was)
            moved = tuple(chosen if (k > 0 and x == colour) else x for k, x in enumerate(i))
            self.assertTrue(i in kept or moved in kept, f"the game's instruction {i} is gone")
        kills = lambda m: sum(1 for i in m if i[0] in (252, 4416))  # noqa: E731  OpKill, OpTerminateInvocation
        self.assertEqual((kills(got) > 0, kills(got)), (True, kills(game)), "the alpha test still discards")

    @unittest.skipUnless(os.environ.get("KILN_GAME"), "needs KILN_GAME (a game folder, read only)")
    def test_another_fragment_shader_is_not_grid(self):
        _, other = game_fragment_shaders()
        r, out = graft(other, self.code)
        self.assertEqual((r["verdict"], r["rc"], out), ("not_grid", 1, None), r)

    @unittest.skipUnless(os.environ.get("KILN_GAME"), "needs KILN_GAME (a game folder, read only)")
    def test_a_grid_shader_of_another_shape_is_refused(self):
        fs, _ = game_fragment_shaders()
        w = list(struct.unpack(f"<{len(fs) // 4}I", fs))
        out_var = next(i[2] for i in instructions(fs) if i[0] == 59 and i[3] == 3)
        # a second store of the colour, right after the first
        i = 5
        while not (w[i] & 0xFFFF == 62 and w[i] >> 16 == 3 and w[i + 1] == out_var):
            i += w[i] >> 16
        twice = w[:i + 3] + w[i:i + 3] + w[i + 3:]
        r, out = graft(struct.pack(f"<{len(twice)}I", *twice), self.code)
        self.assertEqual((r["verdict"], out), ("refused", None), r)
        self.assertIn("2 stores of the colour", r["why"])
        # an older SPIR-V (1.0) than Kiln's module: the module's code can't go into it
        self.assertGreater(struct.unpack_from("<I", self.code, 4)[0], 0x00010000)
        older = [w[0], 0x00010000, *w[2:]]
        r, out = graft(struct.pack(f"<{len(older)}I", *older), self.code)
        self.assertEqual((r["verdict"], out), ("refused", None), r)
        self.assertIn("newer SPIR-V", r["why"])


@unittest.skipUnless(HAVE_GLSLANG, "needs glslangValidator")
class ManyCases(unittest.TestCase):
    def test_forty_materials_each_their_own_tint(self):
        tmp = Path(tempfile.mkdtemp(prefix="kiln-surface-many-"))
        try:
            solid = build({"solid": SOLID})["solid"][0]
            mods = [MatMod(tmp, f"m{i}", {f"x{j}": {"kind": "transparent", "tint": "#%02x%02x40" % (i * 50, j * 30), "shader": "s.spv",
                                                     "shaderConstants": [0.5 + j * 0.05, 1.0]} for j in range(8)}, files={"s.spv": solid})
                    for i in range(5)]
            c = cook(*mods, tmp=tmp)
            self.assertEqual(c.report["surfaceModule"]["cases"], 40)
            self.assertEqual(len(c.report["surfaceModule"]["hooks"]), 1)
            probe = Probe((c.out / "cooked" / "surface.spv").read_bytes())
            for m in c.report["materials"]:
                rec = m["record"]
                tint = [x / 0.5 for x in floats(rec[2:5])]
                alpha = 0.5 + int(m["name"][1:]) * 0.05
                hit, col = probe(rec)
                self.assertTrue(hit, m["name"])
                for got, want in zip(col, [x * alpha for x in tint] + [alpha]):
                    self.assertAlmostEqual(got, want, places=5)
        finally:
            shutil.rmtree(tmp, ignore_errors=True)


if __name__ == "__main__":
    unittest.main()
