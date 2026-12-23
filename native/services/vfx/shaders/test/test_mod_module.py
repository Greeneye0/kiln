# SPDX-License-Identifier: MIT
"""A mod's particle hooks (ShaderBlock), linked into Kiln's sprite and run on the CPU through spvsim with the protocol checks of harness.py.

    python3 native/services/vfx/shaders/test/test_mod_module.py -v

Links mods/samples/ShaderSample/shaders/build/swirl.spv (two hooks, built by kiln-vfxcook shader build) the way the game's cook does, and
runs the result next to Kiln's own sprite on the same block. Shows that the linked module keeps every list and counter invariant, that
the hooks change what they should, and that hostile hooks (endless loops, wild indices, NaN everywhere) stay contained: they end, they
never touch a buffer, and nothing non-finite is drawn. Not shown: how it looks, or that the game compiles it.
"""
import math
import re
import sys
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[4]
sys.path.insert(0, str(HERE))
sys.path.insert(0, str(ROOT / "tools/kfc"))

import hooks  # noqa: E402
from harness import P, Entry, World, emitter_block, sprite_block  # noqa: E402
from spvsim import Sim  # noqa: E402

BUILD = HERE.parent / "build"
EMITTER = Sim((BUILD / "kiln_emitter.spv").read_bytes())
SPRITE = Sim((BUILD / "kiln_sprite.spv").read_bytes())
HOOKED = Sim((BUILD / "kiln_sprite_hooked.spv").read_bytes())
SWIRL_FILE = ROOT / "mods/samples/ShaderSample/shaders/build/swirl.spv"
SWIRL_CODE, SWIRL_REPORT = hooks.link(SWIRL_FILE)
SWIRL = Sim(SWIRL_CODE)


def world(child, user, n=24, ticks=0, **params):
    block = sprite_block(life=(5, 5), speed=(0.5, 0.5), spread=P["KS_SPREAD_SPHERE"], shape=P["KS_SHAPE_DISC"], shape_size=(1.5, 0, 0), user=user, **params)
    w = World([Entry(EMITTER, depth=0, child=1, state_size=P["KE_STATE_SIZE"], params=emitter_block(duration=0.001, burst=n)),
               Entry(child, depth=1, parent=0, max_count=64, state_size=P["KS_STATE_SIZE"], params=block)], position=(0.0, 0.0, 0.0))
    for _ in range(ticks):
        w.tick()
        w.check()
    return w


def by_position(draws):
    return sorted(draws, key=lambda d: d["position"])


class Linked(unittest.TestCase):
    def test_the_hook_module_is_stamped_and_holds_no_buffer(self):
        code = SWIRL_FILE.read_bytes()
        self.assertRegex(code, rb"kiln-vfx-hooks-[12]")   # the sample's committed module is of hook ABI 1, and stays good
        self.assertNotIn(b"g_chunkStateDataBuffer", code)
        self.assertEqual(SWIRL_REPORT["hooks"], ["update", "draw"])

    def test_the_linked_sprite_with_no_hooks_is_kilns_sprite(self):
        a = by_position(world(SPRITE, [6.0, 0.8, 0.4], ticks=20).draws())
        b = by_position(world(HOOKED, [6.0, 0.8, 0.4], ticks=20).draws())
        self.assertEqual(len(a), len(b))
        for x, y in zip(a, b):
            for k in ("position", "color", "scale"):
                for p, q in zip(x[k], y[k]):
                    self.assertAlmostEqual(p, q, 5)

    def test_keeps_the_protocol(self):
        w = world(SWIRL, [6.0, 0.8, 0.4], ticks=40)
        self.assertEqual(len(w.draws()), 24)

    def test_hooks_change_motion_and_look(self):
        plain = world(SPRITE, [6.0, 0.8, 0.4], ticks=40).draws()
        swirl = world(SWIRL, [6.0, 0.8, 0.4], ticks=40).draws()
        moved = sum(math.dist(a["position"], b["position"]) for a, b in zip(by_position(plain), by_position(swirl)))
        self.assertGreater(moved, 1.0)
        self.assertTrue(any(abs(d["rotation"][2]) > 1e-3 for d in swirl))
        self.assertGreater(max(d["color"][0] for d in swirl), max(d["color"][0] for d in plain))

    def test_zero_constants_is_the_plain_motion_plus_lift(self):
        plain = world(SPRITE, [0, 0, 0], ticks=10).draws()
        swirl = world(SWIRL, [0, 1, 0], ticks=10).draws()
        for a, b in zip(by_position(plain), by_position(swirl)):
            for x, y in zip(a["position"], b["position"]):
                self.assertAlmostEqual(x, y, 4)

    def test_wild_constants_stay_contained(self):
        for user in ([1e30, 1.0, 0.0], [float("nan"), 1.0, 0.0], [0.0, 1.0, float("inf")]):
            w = world(SWIRL, user, ticks=5)
            w.check()
            for d in w.draws():
                self.assertTrue(all(math.isfinite(c) for c in d["position"] + d["color"] + d["scale"]))


HEAD = '#include "kiln_hooks.hlsl"\n'
TAIL = '#include "kiln_hooks_main.hlsl"\n'

# A module of hook ABI 1 that puts every member of that ABI's KilnContext into something drawn, and what 33.27 linked it into
# (both built by 33.27's kiln-vfxcook from probe.hlsl). Don't rebuild them with a newer Kiln.
ABI1 = HERE / "fixtures/hooks_abi1"


def probed(sim):
    """One second of a world where every member of the context has a value of its own."""
    w = world(sim, [0.3, 0.7, 1.1, 0.2, 0.05, 0.11, 0.13, 0.17], n=8)
    w.set_instance(position=(3.0, 5.0, 7.0), orientation=(0.0, 0.6, 0.0, 0.8), scale=(2.0, 2.0, 2.0))
    w.set_frame(camera_position=(1.0, 2.0, 3.0), wind=(0.4, 0.0, 0.3), sun=(0.0, 0.8, 0.6))
    w.set_play(color=(200, 150, 100, 220), size=1.5, speed=0.75, brightness=0.5, count=1.0, numbers=(1.0, 2.0))
    for _ in range(30):
        w.tick()
        w.check()
    return sorted(w.draws(), key=lambda d: d["position"])


class OlderModules(unittest.TestCase):
    """A module built against hook ABI 1 keeps working, and draws what it drew."""

    def test_a_module_of_abi_1_draws_what_33_27_drew(self):
        code, report = hooks.link(ABI1 / "probe.spv")
        self.assertEqual(report["abi"], "1")
        self.assertEqual(report["hooks"], ["update", "draw"])
        then = probed(Sim((ABI1 / "probe.linked-33.27.spv").read_bytes()))
        now = probed(Sim(code))
        self.assertEqual(len(then), 8)
        self.assertNotEqual([d["color"] for d in then], [d["color"] for d in probed(SPRITE)])   # the hooks did run
        self.assertEqual(now, then)

    @unittest.skipUnless(hooks.HAVE_GLSLANG, "glslangValidator not installed")
    def test_the_same_source_built_today_draws_the_same(self):
        code, report = hooks.build_and_link((ABI1 / "probe.hlsl").read_text())
        self.assertEqual(report["abi"], "1")   # it reads nothing new, so it is built in the form older Kilns link too
        self.assertEqual(probed(Sim(code)), probed(Sim((ABI1 / "probe.linked-33.27.spv").read_bytes())))

    @unittest.skipUnless(hooks.HAVE_GLSLANG, "glslangValidator not installed")
    def test_the_same_source_built_today_is_33_27s_module(self):
        then = (ABI1 / "probe.spv").read_bytes()
        now, report = hooks.build((ABI1 / "probe.hlsl").read_text(), "probe")
        self.assertTrue(report["ok"], report)
        if now[8:12] != then[8:12]:   # the compiler's own version, in the module's header
            self.skipTest("another glslang than the one that built the module of 33.27")
        self.assertEqual(now, then)


@unittest.skipUnless(hooks.HAVE_GLSLANG, "glslangValidator not installed")
class Context(unittest.TestCase):
    """What hook ABI 2 added to KilnContext: the frame's camera, the effect's numbers, the particle's index."""

    TURNED = (0.0, math.sin(math.pi / 4), 0.0, math.cos(math.pi / 4))   # a quarter turn about +y: forward +x, up +y
    TIPPED = (math.sin(math.pi / 4), 0.0, 0.0, math.cos(math.pi / 4))   # a quarter turn about +x: forward -y, up +z

    def colours(self, expression, turn=None, numbers=(), magic=True, n=8, user=(0, 0, 0)):
        code, _ = hooks.build_and_link(HEAD + f"void see(inout KilnLook l, KilnSprite s, KilnContext c) {{ l.color = {expression}; }}\n"
                                       "#define KILN_DRAW see\n" + TAIL)
        w = world(Sim(code), list(user), n=n)
        w.set_frame(camera_position=(4.0, 5.0, 6.0), camera_orientation=turn)
        w.set_play(numbers=numbers, magic=magic)
        for _ in range(3):
            w.tick()
            w.check()
        return [d["color"] for d in w.draws()]

    def one(self, expression, want, **kw):
        got = self.colours(expression, **kw)
        self.assertTrue(got)
        for colour in got:
            for a, b in zip(colour, want):
                self.assertAlmostEqual(a, b, 4, f"{expression}: {colour} instead of {want}")

    def test_the_camera_of_the_frame(self):
        self.one("c.cameraPosition", (4, 5, 6))
        self.one("c.cameraForward", (0, 0, 1))
        self.one("c.cameraForward", (1, 0, 0), turn=self.TURNED)
        self.one("c.cameraUp", (0, 1, 0), turn=self.TURNED)
        self.one("c.cameraForward + 2.0f", (2, 1, 2), turn=self.TIPPED)   # a colour can't be negative
        self.one("c.cameraUp", (0, 0, 1), turn=self.TIPPED)

    def test_the_effects_numbers(self):
        numbers = (1.5, 2.5, 3.5, 4.5, 5.5, 6.5, 7.5, 40.0)
        self.one("c.numbers0.xyz", (1.5, 2.5, 3.5), numbers=numbers)
        self.one("float3(c.numbers0.w, c.numbers1.x, c.numbers1.y)", (4.5, 5.5, 6.5), numbers=numbers)
        self.one("float3(c.numbers1.z, c.numbers1.w, 0.0f)", (7.5, 40.0, 0.0), numbers=numbers)
        self.one("c.numbers0.xyz + 10.0f", (7.0, 10.0, 9.0), numbers=(-3.0, 0.0, -1.0))

    def test_a_number_that_is_not_finite_reads_as_0(self):
        bad = (float("nan"), float("inf"), float("-inf"), 5.0)
        # +1 so that a particle a NaN had killed would not pass for a zero
        self.one("c.numbers0.xyz + 1.0f", (1, 1, 1), numbers=bad)
        self.one("c.numbers0.www", (5, 5, 5), numbers=bad)

    def test_a_block_that_is_not_kilns_has_no_numbers(self):
        self.one("c.numbers0.xyz + 1.0f", (1, 1, 1), numbers=(9.0, 9.0, 9.0), magic=False)

    def test_every_particle_has_its_own_index(self):
        got = self.colours("float3((float)c.index, 0.0f, 0.0f)", n=8)
        self.assertEqual(sorted(round(c[0]) for c in got), list(range(8)))

    def test_the_examples_in_the_docs_build_and_run(self):
        doc = (ROOT / "docs/kiln/modding/shaders.md").read_text()
        examples = [b for b in re.findall(r"```hlsl\n(.*?)```", doc, re.S) if '#include "kiln_hooks_main.hlsl"' in b]
        self.assertGreaterEqual(len(examples), 2)
        for source in examples:
            code, report = hooks.build_and_link(source)
            self.assertEqual(report["hooks"], ["update", "draw"])
            w = world(Sim(code), [6.0, 0.8, 0.4])
            w.set_frame(camera_position=(0.0, 0.0, -20.0))   # looking along +z at the effect: the second example hides what is too near
            w.set_play(numbers=(1.0, 0.5))
            for _ in range(10):
                w.tick()
                w.check()
            self.assertEqual(len(w.draws()), 24, source.splitlines()[0])


@unittest.skipUnless(hooks.HAVE_GLSLANG, "glslangValidator not installed")
class Hostile(unittest.TestCase):
    """Hooks written to hurt. Each is built, linked and run for real: the harness faults on any access outside a buffer."""

    def run_hook(self, body, draw=None, ticks=6, n=8):
        src = HEAD + f"void up(inout KilnSprite s, KilnContext c) {{ {body} }}\n#define KILN_UPDATE up\n"
        if draw:
            src += f"void dr(inout KilnLook l, KilnSprite s, KilnContext c) {{ {draw} }}\n#define KILN_DRAW dr\n"
        code, report = hooks.build_and_link(src + TAIL)
        sim = Sim(code)
        w = world(sim, [1.0, 2.0, 3.0], n=n)
        for _ in range(ticks):
            w.tick()
            w.check()
        return w, sim, report

    def test_an_endless_loop_ends(self):
        w, sim, report = self.run_hook("while (true) { s.aux += 1.0f; }")
        self.assertEqual(report["loops"], 1)
        self.assertGreater(report["loopCap"], 0)
        # every invocation ended; the loop ran at most the cap
        self.assertEqual(len(w.draws()), 8)

    def test_nested_endless_loops_end_within_the_budget(self):
        w, sim, report = self.run_hook("for (;;) { for (;;) { do { s.spin += 1.0f; } while (s.spin > -1.0f); } }")
        self.assertEqual(report["loops"], 3)
        per = sim.steps / (8 * 6)
        # the sprite's own work plus the capped hook: far below what an unbounded loop would reach
        self.assertLess(per, 20 * report["budget"])

    def test_loops_in_called_functions_share_the_cap(self):
        src = HEAD + ("float burn(float x) { while (x > -1.0f) { x += 1.0f; } return x; }\n"
                      "void up(inout KilnSprite s, KilnContext c) { for (int i = 0; i < 1000000; i++) { s.aux += burn(s.aux); } }\n"
                      "#define KILN_UPDATE up\n") + TAIL
        code, report = hooks.build_and_link(src)
        self.assertEqual(report["loops"], 2)
        w = world(Sim(code), [0, 0, 0], n=4)
        for _ in range(3):
            w.tick()
            w.check()

    def test_wild_indices_are_clamped(self):
        w, sim, report = self.run_hook(
            "float a[4] = {1.0f, 2.0f, 3.0f, 4.0f}; int k = (int)(s.position.x * 1e9f) - 2000000000;"
            " a[k] = 5.0f; s.velocity.x += a[k + 7] + c.user0[k] + s.position[k];")
        self.assertGreaterEqual(report["clampedIndices"], 3)
        self.assertEqual(len(w.draws()), 8)

    def test_nan_everywhere_kills_or_falls_back(self):
        nan = "asfloat(0x7fc00000u)"
        w, sim, report = self.run_hook(
            f"s.position = {nan}; s.velocity = 1.0f / 0.0f; s.age = {nan}; s.roll = {nan}; s.spin = {nan}; s.aux = {nan};",
            draw=f"l.color = {nan}; l.scale = {nan}; l.alpha = {nan}; l.roll = {nan};")
        self.assertEqual(w.draws(), [])
        for c, e in zip(w.chunks, w.entries):
            if e.depth == 1:
                self.assertEqual(w.counter(w.active_counter(c)), 0, "every particle died")

    def test_nan_look_only_is_not_drawn(self):
        w, _, _ = self.run_hook("", draw="l.color = asfloat(0x7f800000u); l.alpha = asfloat(0x7fc00000u);")
        self.assertEqual(w.draws(), [])
        for d in w.draws():
            self.assertTrue(all(math.isfinite(x) for x in d["color"]))

    def test_finite_hook_outputs_cannot_overflow_the_final_draw(self):
        code, _ = hooks.build_and_link(HEAD +
            "void up(inout KilnSprite s, KilnContext c) { s.age = 3e38f; s.life = 3.1e38f; }\n"
            "#define KILN_UPDATE up\n" + TAIL)
        w = world(Sim(code), [0, 0, 0], n=1, fps=1e6, flipbook=(1 << 16) | 1)
        # The hook returns finite floats, but age * fps overflows after sanitization.
        w.tick()
        w.check()
        for d in w.draws():
            self.assertTrue(math.isfinite(d["flipbookTime"]), d)


if __name__ == "__main__":
    unittest.main()
