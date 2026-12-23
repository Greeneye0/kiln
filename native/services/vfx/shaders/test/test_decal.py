# SPDX-License-Identifier: MIT
"""Kiln's decal modules (kiln_decal.spv; kiln_decal_grass.spv, which also flattens grass), run on the CPU through spvsim, or on a real GPU with --device. No game.

    python3 native/services/vfx/shaders/test/test_decal.py -v
    python3 native/services/vfx/shaders/test/test_decal.py --device NVIDIA -v     (needs shaders/gpu/build.sh)

The record is the game's keen::ForwardDecalData (112 B) on list 35 with {key, index} on list 36, as the game's decal modules write it; the grass
module puts a second one on list 12 with {key, index} on 11, as the game's boss decals do.
With KILN_GAME set (a client folder, read only), the game's own VfxDecalsInstanceWriteback, ClusterCullingCullDecals and
ClusterCullingCullDetailScatterDecals run over the records, on the CPU.
What this can't show: whether the game draws the record (the real DeferredLighting test and a client do).
"""
import math
import os
import random
import struct
import sys
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[4]
sys.path.insert(0, str(HERE))
sys.path.insert(0, str(ROOT / "tools/kfc"))

DEVICE = None
if "--device" in sys.argv:
    at = sys.argv.index("--device")
    DEVICE = sys.argv[at + 1]
    del sys.argv[at:at + 2]

from harness import COUNTERS, DECALS, DECAL_SORT, GRASS, GRASS_SORT, KU, P, STATE, Entry, World, decal_block  # noqa: E402
from spvsim import Buffer, Sim, f2u  # noqa: E402
from kfc.spirv import Module  # noqa: E402
from kfc.vfx import check_module  # noqa: E402

BUILD = HERE.parent / "build"
DECAL = (BUILD / "kiln_decal.spv").read_bytes() if (BUILD / "kiln_decal.spv").is_file() else b""
FLATTEN = (BUILD / "kiln_decal_grass.spv").read_bytes() if (BUILD / "kiln_decal_grass.spv").is_file() else b""

SHARED = {}


def sim(code):
    return SHARED.setdefault(code, Sim(code))


if DEVICE:
    import gpu  # noqa: E402

    GPU = gpu.start(DEVICE, [DECAL, FLATTEN])
    _GpuWorld = gpu.GpuWorld
    ALIVE = []

    class World(_GpuWorld):  # noqa: F811
        def __init__(self, *a, **kw):
            super().__init__(*a, **kw)
            ALIVE.append(self)
            while len(ALIVE) > 4:
                ALIVE.pop(0).close()


def entry(block):
    return Entry(DECAL if DEVICE else sim(DECAL), depth=0, state_size=P["KD_STATE_SIZE"], params=block)


def world(block=None, position=(10.0, 20.0, 30.0), **kw):
    return World([entry(block if block is not None else decal_block())], position=position, **kw)


def grass_world(block=None, position=(10.0, 20.0, 30.0), **kw):
    assert FLATTEN, "shaders/build/kiln_decal_grass.spv is missing"
    block = block if block is not None else decal_block(flatten=1.0)
    return World([Entry(FLATTEN if DEVICE else sim(FLATTEN), depth=0, state_size=P["KD_STATE_SIZE"], params=block)], position=position, **kw)


def count(w, kind="decal"):
    return w.counter(w.draw_counters[kind])


def record(w, i=0, binding=DECALS):
    """ForwardDecalData as the GPU left it."""
    b = w.buf[binding]
    o = 112 * i
    f = lambda off, n: tuple(b.f32(o + off + 4 * k) for k in range(n))
    return dict(rows=[f(16 * r, 4) for r in range(3)], sphere=f(0x30, 4), color=f(0x40, 4), emissive=f(0x50, 4),
                material=b.u32(o + 0x60), normal_fade=b.f32(o + 0x64), layer_mask=b.u32(o + 0x68), composition=b.u32(o + 0x6c))


def sort_entry(w, i=0, binding=DECAL_SORT):
    s = w.buf[binding]
    return s.u32(8 * i), s.u32(8 * i + 4)


def project(r, point):
    """The box coordinates of a world point, as DeferredLighting computes them with the camera at the origin."""
    return tuple(sum(row[k] * point[k] for k in range(3)) + row[3] for row in r["rows"])


def quat_y(degrees):
    a = math.radians(degrees) / 2
    return (0.0, math.sin(a), 0.0, math.cos(a))


class Interface(unittest.TestCase):
    def test_shape_as_the_game_expects(self):
        self.assertTrue(DECAL, "shaders/build/kiln_decal.spv is missing")
        m = Module(DECAL)
        self.assertEqual(m.entry_points, [(5, "cs_main")])
        self.assertEqual(m.local_size, (32, 1, 1))
        self.assertEqual(check_module(DECAL), [])

    def test_binds_the_decal_lists_and_no_other_draw_list(self):
        bound = set(sim(DECAL).m.bindings())
        self.assertIn(DECALS, bound)
        self.assertIn(DECAL_SORT, bound)
        for other in ((1, 1), (1, 3), (1, 4), (1, 9), (1, 11), (1, 12)):
            self.assertNotIn(other, bound)

    def test_block_and_state_sizes(self):
        self.assertEqual(P["KD_BLOCK_SIZE"], 80)
        self.assertEqual(P["KD_STATE_SIZE"], 32)


class Record(unittest.TestCase):
    def test_one_record_per_decal(self):
        w = world(decal_block(material=5, half=(0.8, 0.4, 0.25), color=(1.0, 0.5, 0.25, 0.5), normal_fade=0.8))
        w.tick()
        w.check()
        self.assertEqual(count(w), 1)
        r = record(w)
        self.assertEqual(r["material"], 5)
        self.assertAlmostEqual(r["normal_fade"], 0.8, 6)
        self.assertEqual((r["layer_mask"], r["composition"]), (0, 0))
        self.assertEqual(r["emissive"], (0.0, 0.0, 0.0, 0.0))
        # premultiplied: rgb = tint * brightness * alpha, a = alpha
        for got, want in zip(r["color"], (0.5, 0.25, 0.125, 0.5)):
            self.assertAlmostEqual(got, want, 6)
        self.assertEqual(r["sphere"][:3], (10.0, 20.0, 30.0))
        self.assertAlmostEqual(r["sphere"][3], math.sqrt(0.8 ** 2 + 0.4 ** 2 + 0.25 ** 2), 5)
        self.assertEqual(sort_entry(w)[1], 0)

    def test_box_projects_the_image_flat_its_top_along_forward(self):
        c = (10.0, 20.0, 30.0)
        w = world(decal_block(half=(2.0, 1.0, 0.5)), position=c)
        w.tick()
        r = record(w)
        add = lambda d: tuple(c[k] + d[k] for k in range(3))
        near = lambda got, want: [self.assertAlmostEqual(a, b, 4) for a, b in zip(got, want)]
        near(project(r, c), (0, 0, 0))
        near(project(r, add((2.0, 0, 0))), (1, 0, 0))     # the image's right edge is +x
        near(project(r, add((0, 0, 1.0))), (0, 1, 0))     # its top edge is +z (forward)
        near(project(r, add((0, 0.5, 0))), (0, 0, -1))    # the painted side is up (-row2)
        near(project(r, add((0, -0.5, 0))), (0, 0, 1))

    def test_turning_the_effect_turns_the_decal(self):
        c = (1.0, 2.0, 3.0)
        w = world(decal_block(half=(1.0, 1.0, 1.0)), position=c)
        w.set_instance(orientation=quat_y(90.0))
        w.tick()
        r = record(w)
        # a quarter turn about +y turns +x into -z, +z into +x
        near = lambda got, want: [self.assertAlmostEqual(a, b, 4) for a, b in zip(got, want)]
        near(project(r, (c[0], c[1], c[2] - 1.0)), (1, 0, 0))
        near(project(r, (c[0] + 1.0, c[1], c[2])), (0, 1, 0))

    def test_offset_and_scale(self):
        w = world(decal_block(half=(1.0, 0.5, 0.25), offset=(0.0, 0.0, 2.0)), position=(0.0, 0.0, 0.0))
        w.set_instance(scale=(3.0, 3.0, 3.0))
        w.set_play(size=2.0)
        w.tick()
        r = record(w)
        self.assertEqual(r["sphere"][:3], (0.0, 0.0, 6.0))   # the offset scales with the effect, not with the size parameter
        self.assertAlmostEqual(r["sphere"][3], 6.0 * math.sqrt(1.0 + 0.25 + 0.0625), 4)
        for got, want in zip(project(r, (6.0, 0.0, 6.0)), (1.0, 0.0, 0.0)):
            self.assertAlmostEqual(got, want, 4)

    def test_play_tint_alpha_and_brightness(self):
        w = world(decal_block(color=(1.0, 1.0, 1.0, 0.8)))
        w.set_play(color=(255, 0, 0, 128), brightness=2.0)
        w.tick()
        a = 0.8 * 128 / 255
        for got, want in zip(record(w)["color"], (2.0 * a, 0.0, 0.0, a)):
            self.assertAlmostEqual(got, want, 5)


class Yaw(unittest.TestCase):
    def angle(self, w):
        r = record(w)
        axis = (r["rows"][0][0], r["rows"][0][1], r["rows"][0][2])   # right / half
        half = 1.0 / math.sqrt(sum(a * a for a in axis))
        return math.atan2(-axis[2] * half, axis[0] * half)

    def one(self, block, position=(10.0, 20.0, 30.0), seed=1):
        w = world(block, position=position, seed=seed)
        w.tick()
        return self.angle(w)

    def test_every_player_sees_the_same_angle(self):
        b = decal_block(yaw=(0.0, 6.28318531), seed=77)
        self.assertAlmostEqual(self.one(b, seed=1), self.one(b, seed=2), 6)   # not the particle's random seed

    def test_the_place_and_the_block_pick_the_angle(self):
        b = decal_block(yaw=(0.0, 6.28318531), seed=77)
        angles = {round(self.one(b, position=(float(i), 0.0, 0.0)), 4) for i in range(8)}
        self.assertGreater(len(angles), 4)
        self.assertNotAlmostEqual(self.one(b), self.one(decal_block(yaw=(0.0, 6.28318531), seed=78)), 3)

    def test_angle_stays_in_the_range(self):
        for i in range(12):
            a = self.one(decal_block(yaw=(1.0, 1.5), seed=i), position=(i * 3.0, 1.0, -i))
            self.assertGreaterEqual(a, 1.0 - 1e-4)
            self.assertLessEqual(a, 1.5 + 1e-4)
        self.assertAlmostEqual(self.one(decal_block(yaw=(1.25, 1.25))), 1.25, 4)

    def test_angle_is_kept_while_the_effect_moves(self):
        w = world(decal_block(yaw=(0.0, 6.28318531), seed=5))
        w.tick()
        first = self.angle(w)
        w.set_instance(position=(100.0, 0.0, 5.0))
        w.tick()
        self.assertAlmostEqual(self.angle(w), first, 6)


class Fades(unittest.TestCase):
    def alpha(self, w):
        return record(w)["color"][3] if count(w) else 0.0

    def run_ticks(self, w, n):
        seen = []
        for _ in range(n):
            w.tick()
            w.check()
            seen.append(self.alpha(w))
        return seen

    def test_fade_in(self):
        seen = self.run_ticks(world(decal_block(fade_in=0.1)), 8)
        for i in range(5):
            self.assertAlmostEqual(seen[i], (i + 1) / 6.0, 4)
        self.assertAlmostEqual(seen[7], 1.0, 6)

    def test_lifetime_and_fade_out(self):
        w = world(decal_block(lifetime=0.2, fade_out=0.1))
        seen = self.run_ticks(w, 14)
        self.assertAlmostEqual(seen[0], 1.0, 4)
        self.assertAlmostEqual(seen[8], (0.2 - 9 / 60) / 0.1, 3)   # tick 9: age 0.15
        self.assertEqual(seen[-1], 0.0, "gone after its lifetime")
        self.assertEqual(w.counter(w.active_counter(w.chunks[0])), 0)

    def test_no_lifetime_stays(self):
        w = world(decal_block())
        seen = self.run_ticks(w, 40)
        self.assertEqual(seen[-1], 1.0)
        self.assertEqual(w.counter(w.active_counter(w.chunks[0])), 1)

    def test_stopping_fades_it_out(self):
        w = world(decal_block(fade_out=0.1))
        self.run_ticks(w, 3)
        w.set_instance(flags=0)
        seen = self.run_ticks(w, 10)
        self.assertAlmostEqual(seen[0], 1.0, 4)
        self.assertAlmostEqual(seen[3], 1.0 - 3 / 6.0, 3)
        self.assertEqual(seen[-1], 0.0)
        self.assertEqual(w.counter(w.active_counter(w.chunks[0])), 0)

    def test_stopping_without_a_fade_removes_it_at_once(self):
        w = world(decal_block())
        self.run_ticks(w, 2)
        w.set_instance(flags=0)
        self.assertEqual(self.run_ticks(w, 1), [0.0])


class Grass(unittest.TestCase):
    """kiln_decal_grass: the visible record as ever, and a second one in the game's list of decals that flatten scattered grass. The game shrinks a
    grass instance by mix(1, the material's scatter map, color.a), so color.a is how hard this decal flattens right now."""

    def test_shape_as_the_game_expects(self):
        self.assertTrue(FLATTEN, "shaders/build/kiln_decal_grass.spv is missing")
        m = Module(FLATTEN)
        self.assertEqual(m.entry_points, [(5, "cs_main")])
        self.assertEqual(m.local_size, (32, 1, 1))
        self.assertEqual(check_module(FLATTEN), [])

    def test_binds_what_the_plain_module_binds_and_the_grass_list(self):
        self.assertTrue(FLATTEN, "shaders/build/kiln_decal_grass.spv is missing")
        self.assertEqual(set(sim(FLATTEN).m.bindings()), set(sim(DECAL).m.bindings()) | {GRASS, GRASS_SORT})

    def test_block_size(self):
        self.assertEqual((P["KD_FLATTEN"], P["KD_GRASS_BLOCK_SIZE"]), (P["KD_BLOCK_SIZE"], 84))

    def test_the_visible_record_is_the_plain_modules(self):
        kw = dict(material=5, half=(0.8, 0.4, 0.25), color=(1.0, 0.5, 0.25, 0.5), offset=(0.0, 0.0, 1.0), yaw=(0.5, 2.0), fade_in=0.1)
        plain, flat = world(decal_block(**kw)), grass_world(decal_block(flatten=0.75, **kw))
        for _ in range(3):
            plain.tick()
            flat.tick()
        flat.check()
        self.assertEqual(count(flat), 1)
        self.assertEqual(bytes(flat.buf[DECALS].data[:112]), bytes(plain.buf[DECALS].data[:112]))
        self.assertEqual(bytes(flat.buf[DECAL_SORT].data[:8]), bytes(plain.buf[DECAL_SORT].data[:8]))

    def test_everything_but_the_grass_list_is_the_plain_modules(self):
        """Made-up decals through both modules, tick by tick: every buffer they share (records, sort keys, counters, state) stays the same, byte
        for byte, also when either list is full or the game gives it no room, and past the end of a fade or a stop."""
        rand = random.Random(20261223)
        drawn = flattened = 0
        for n in range(30):
            kw = [dict(material=rand.choice((0, 1, 9, 9)), lifetime=rand.choice((0.0, 0.1, 5.0)), fade_in=rand.choice((0.0, 0.05)),
                       fade_out=rand.choice((0.0, 0.06)), half=tuple(rand.choice((0.0, 0.3, 2.0, 1e6, float("nan"))) if rand.random() < 0.1
                                                                     else rand.uniform(0.1, 4.0) for _ in range(3)),
                       color=(rand.random(), rand.random(), rand.random(), rand.choice((0.0, 0.4, 1.0))), normal_fade=rand.random(),
                       offset=tuple(rand.uniform(-3, 3) for _ in range(3)), yaw=(rand.uniform(-3, 0), rand.uniform(0, 3)), seed=rand.getrandbits(32))
                  for _ in range(4)]
            flatten = [rand.choice((0.0, 0.5, 1.0)) for _ in kw]
            caps = dict(decal_cap=rand.choice((0, 2, 64, 64)), grass_cap=rand.choice((0, 2, 64, 64)))
            place = tuple(rand.uniform(-50, 50) for _ in range(3))
            worlds = [World([Entry(code if DEVICE else sim(code), depth=0, state_size=P["KD_STATE_SIZE"], params=b) for b in blocks], position=place, **caps)
                      for code, blocks in ((DECAL, [decal_block(**k) for k in kw]), (FLATTEN, [decal_block(flatten=f, **k) for f, k in zip(flatten, kw)]))]
            play = dict(color=tuple(rand.getrandbits(8) for _ in range(4)), size=rand.uniform(0.2, 3), brightness=rand.uniform(0, 3), age=rand.choice((0.0, 0.07)))
            turn = quat_y(rand.uniform(0, 360))
            stop = rand.randrange(2, 16)
            for tick in range(12):
                for w in worlds:
                    w.set_play(**play)
                    w.set_instance(orientation=turn, flags=(tick < stop) | (2 if tick == 4 else 0))
                    for i in range(5):
                        w.buf[(1, 0)].put_f32(KU["frustum"] + i * 16 + 12, 3.0 if tick % 3 == 2 else -1e6)
                    w.tick(phase=1 if tick == 6 else 2 if tick == 7 else 0, shuffle=False)
                    w.check()
                plain, flat = worlds
                at = f"case {n}, tick {tick}"
                for b in (DECALS, DECAL_SORT, STATE):
                    self.assertEqual(flat.buf[b].data, plain.buf[b].data, f"{at}: {b}")
                counters = [bytearray(w.buf[COUNTERS].data) for w in worlds]
                struct.pack_into("<I", counters[1], flat.draw_counters["grass"], 0)   # the one that may differ
                self.assertEqual(counters[1], counters[0], at)
                self.assertLessEqual(count(flat, "grass"), caps["grass_cap"])
                self.assertEqual(count(plain, "grass"), 0)
                drawn += count(flat)
                flattened += count(flat, "grass")
        self.assertGreater(min(drawn, flattened), 100, "the cases reach both lists")

    def test_one_grass_record_of_the_same_box(self):
        w = grass_world(decal_block(flatten=0.75, material=5, half=(0.8, 0.4, 0.25), color=(1.0, 0.5, 0.25, 0.5), yaw=(1.0, 1.0)))
        w.tick()
        w.check()
        self.assertEqual(count(w, "grass"), 1)
        seen, grass = record(w), record(w, binding=GRASS)
        for k in ("rows", "material", "normal_fade", "layer_mask", "composition", "emissive"):
            self.assertEqual(grass[k], seen[k], k)
        self.assertEqual(grass["sphere"][:3], seen["sphere"][:3])
        self.assertEqual(grass["color"], (0.0, 0.0, 0.0, 0.75))   # no colour: the game reads alpha only
        self.assertEqual(sort_entry(w, binding=GRASS_SORT)[1], 0)

    def test_the_key_is_the_distance_to_the_camera(self):
        w = grass_world(position=(10.0, 20.0, 30.0))
        for i, v in enumerate((4.0, 12.0, 30.0)):
            w.buf[(1, 0)].put_u32(KU["camera_world"] + 4 * i, int(v * 131072))
        w.tick()
        self.assertEqual(sort_entry(w, binding=GRASS_SORT), (f2u(10.0), 0))

    def test_strength_follows_the_fades_and_the_play_alpha_not_the_images(self):
        w = grass_world(decal_block(flatten=0.8, color=(1.0, 1.0, 1.0, 0.3), lifetime=0.2, fade_in=0.05, fade_out=0.1))
        w.set_play(color=(255, 255, 255, 128))
        seen = []
        for _ in range(14):
            w.tick()
            w.check()
            seen.append(record(w, binding=GRASS)["color"][3] if count(w, "grass") else 0.0)
        full = 0.8 * 128 / 255
        self.assertAlmostEqual(seen[0], full / 3, 4)                     # tick 1 of a 0.05 s fade in
        self.assertAlmostEqual(seen[4], full, 4)
        self.assertAlmostEqual(seen[8], full * (0.2 - 9 / 60) / 0.1, 3)  # fading out with the image
        self.assertEqual(seen[-1], 0.0, "gone with the decal")

    def test_stopping_brings_the_grass_back_with_the_fade(self):
        w = grass_world(decal_block(flatten=1.0, fade_out=0.1))
        w.tick()
        w.set_instance(flags=0)
        seen = []
        for _ in range(9):
            w.tick()
            seen.append(record(w, binding=GRASS)["color"][3] if count(w, "grass") else 0.0)
        self.assertAlmostEqual(seen[3], 1.0 - 3 / 6.0, 3)
        self.assertEqual(seen[-1], 0.0)

    def test_offset_and_size(self):
        w = grass_world(decal_block(flatten=1.0, half=(1.0, 0.5, 0.25), offset=(0.0, 0.0, 2.0)), position=(0.0, 0.0, 0.0))
        w.set_instance(scale=(3.0, 3.0, 3.0))
        w.set_play(size=2.0)
        w.tick()
        for got, want in zip(project(record(w, binding=GRASS), (6.0, 0.0, 6.0)), (1.0, 0.0, 0.0)):
            self.assertAlmostEqual(got, want, 4)

    def test_the_grass_sphere_is_the_games_twice_the_box_and_its_size_offset(self):
        w = grass_world(decal_block(flatten=1.0, half=(1.0, 0.5, 0.25)))
        w.buf[(1, 0)].put_f32(KU["grass_size_offset"], 0.5)
        w.tick()
        r = math.sqrt(1.0 + 0.25 + 0.0625)
        self.assertAlmostEqual(record(w)["sphere"][3], r, 5)
        self.assertAlmostEqual(record(w, binding=GRASS)["sphere"][3], 2 * r + 0.5, 5)
        self.assertEqual(record(w, binding=GRASS)["rows"], record(w)["rows"])   # the box itself is the decal's

    def test_grass_just_outside_the_view_is_still_flattened(self):
        w = grass_world()
        up = w.buf[(1, 0)]
        for i in range(5):
            up.put_f32(KU["frustum"] + i * 16 + 12, 1.75)    # every plane: inside only with a radius of at least 1.75
        up.put_f32(KU["grass_size_offset"], 0.5)             # the decal's own radius is 0.75, the grass record's 2
        w.tick()
        self.assertEqual((count(w), count(w, "grass")), (0, 1))
        for i in range(5):
            up.put_f32(KU["frustum"] + i * 16 + 12, 2.25)
        w.tick()
        self.assertEqual((count(w), count(w, "grass")), (0, 0), "further out: neither")

    def test_a_decal_that_paints_nothing_still_flattens(self):
        w = grass_world(decal_block(flatten=1.0, color=(1.0, 1.0, 1.0, 0.0)))
        w.tick()
        w.check()
        self.assertEqual((count(w), count(w, "grass")), (0, 1))

    def test_no_grass_record(self):
        nan, inf = float("nan"), float("inf")
        for name, b in (("flatten 0", decal_block(flatten=0.0)), ("flatten nan", decal_block(flatten=nan)),
                        ("flatten inf", decal_block(flatten=inf)), ("flatten below 0", decal_block(flatten=-1.0))):
            with self.subTest(name):
                w = grass_world(b)
                w.tick()
                self.assertEqual((count(w), count(w, "grass")), (1, 0))
        for name, b in (("no material", decal_block(flatten=1.0, material=0)), ("no box", decal_block(flatten=1.0, half=(0.0, 1.0, 1.0))),
                        ("half nan", decal_block(flatten=1.0, half=(nan, 1.0, 1.0))), ("offset far", decal_block(flatten=1.0, offset=(1e30, 0, 0)))):
            with self.subTest(name):
                w = grass_world(b)
                w.tick()
                self.assertEqual((count(w), count(w, "grass")), (0, 0))

    def test_hidden_and_update_only_write_nothing(self):
        w = grass_world()
        w.set_instance(flags=1 | 2)
        w.tick()
        self.assertEqual(count(w, "grass"), 0)
        w.set_instance(flags=1)
        w.tick(phase=1)
        self.assertEqual(count(w, "grass"), 0)
        w.tick(phase=2)
        self.assertEqual(count(w, "grass"), 1)

    def test_more_than_full_strength_is_full_strength(self):
        w = grass_world(decal_block(flatten=7.0))
        w.tick()
        self.assertEqual(record(w, binding=GRASS)["color"][3], 1.0)

    def test_the_two_lists_have_their_own_capacity(self):
        blocks = [decal_block(flatten=1.0)] * 3
        for decal_cap, grass_cap, want in ((64, 2, (3, 2)), (2, 64, (2, 3)), (64, 0, (3, 0)), (0, 64, (0, 3))):
            with self.subTest(decal_cap=decal_cap, grass_cap=grass_cap):
                w = World([Entry(FLATTEN if DEVICE else sim(FLATTEN), depth=0, state_size=P["KD_STATE_SIZE"], params=b) for b in blocks],
                          decal_cap=decal_cap, grass_cap=grass_cap)
                w.tick()
                w.check()
                self.assertEqual((count(w), count(w, "grass")), want)
                self.assertEqual(sorted(sort_entry(w, i, GRASS_SORT)[1] for i in range(want[1])), list(range(want[1])))


class Order(unittest.TestCase):
    def test_key_is_newest_on_top(self):
        w = world()
        keys = []
        for _ in range(5):
            w.tick()
            keys.append(sort_entry(w)[0])
        self.assertEqual(keys[0], 0xFFFFC000)
        self.assertEqual(keys, sorted(keys, reverse=True), "an older decal sorts below a newer one")
        self.assertEqual(keys[0] - keys[1], 1 << 14)

    def test_kiln_is_above_the_game(self):
        # the game keys a decal (tick << 14 | ...) by its own age in ticks: ten minutes at 60 Hz is 36,000
        w = world()
        for _ in range(10):
            w.tick()
        self.assertGreater(sort_entry(w)[0], 36000 << 14)

    def test_two_decals_of_one_tick_keep_an_order(self):
        w = World([entry(decal_block()), entry(decal_block())], n_instances=2, position=(0.0, 0.0, 0.0))
        w.set_instance(position=(0.0, 0.0, 0.0), flags=1, slot=1)
        w.assign_instance(1, 1)
        w.tick()
        keys = sorted(sort_entry(w, i)[0] for i in range(2))
        self.assertEqual(keys[1] - keys[0], 1 << 7)


def have_game():
    return bool(os.environ.get("KILN_GAME")) and (Path(os.environ["KILN_GAME"]) / "enshrouded.kfc").exists()


@unittest.skipUnless(not DEVICE and have_game(), "needs the game's files (KILN_GAME); runs on the CPU")
class TheGamesShaders(unittest.TestCase):
    """What the game does with a record between Kiln's module and its lighting: it sorts by key (ascending, done here in Python), copies the records
    in that order, and marks for each view cluster which of them can touch it."""

    CELLS = 8                # each way across the screen, one slice in depth
    SPAN, HEIGHT = 8.0, 10.0  # the camera sees 16 m by 16 m, straight down from 10 m

    @classmethod
    def setUpClass(cls):
        import gpu
        gpc = gpu.GpcLayouts()

        def shader(resource, name):
            pipeline = next(p for p in gpc.gpc[resource]["computePipelines"] if p["name"] == name)
            return Sim(gpc.module(resource, pipeline["computeShader"]))

        cls.writeback = shader("vfx/vfx.gpc", "VfxDecalsInstanceWriteback")
        cls.cull = shader("renderer/cluster_culling/cluster_culling.gpc", "ClusterCullingCullDecals")
        cls.grass_cull = shader("renderer/cluster_culling/cluster_culling.gpc", "ClusterCullingCullDetailScatterDecals")

    def setUp(self):
        # the older decal is the second instance, so its place in the list is not the order it was written in
        self.places = {"newer": (3.0, 0.0, 3.0), "older": (-5.0, 0.0, -5.0)}
        blocks = [decal_block(half=(1.0, 0.5, 1.0), offset=self.places[k]) for k in ("newer", "older")]
        w = self.w = World([entry(b) for b in blocks], n_instances=2, position=(0.0, 0.0, 0.0))
        w.set_instance(position=(0.0, 0.0, 0.0), flags=1, slot=1)
        w.assign_instance(1, 1)
        w.set_play(age=0.0, slot=0)
        w.set_play(age=5.0, slot=1)
        w.tick()
        w.check()
        self.assertEqual(count(w), 2)

    def written_back(self):
        """The list the game's shaders read, as its writeback leaves it."""
        w = self.w
        order = Buffer("sorted", len(w.buf[DECAL_SORT].data))
        for i, (key, index) in enumerate(sorted(sort_entry(w, i) for i in range(2))):
            order.put_u32(8 * i, key)
            order.put_u32(8 * i + 4, index)
        data = Buffer("shaderData", 4)
        data.put_u32(0, w.draw_counters["decal"])
        out = Buffer("sortedDecals", len(w.buf[DECALS].data))
        for thread in range(64):
            self.writeback.run({(0, 0): data, (0, 1): order, (0, 2): w.buf[DECALS], (0, 3): out, (0, 4): w.buf[COUNTERS]}, Buffer("pc", 4), thread)
        return out

    def test_writeback_copies_whole_records_oldest_first(self):
        out = self.written_back()
        written = {self.w.buf[DECALS].data[112 * i:112 * i + 112].hex() for i in range(2)}
        copied = [out.data[112 * i:112 * i + 112].hex() for i in range(2)]
        self.assertEqual(set(copied), written, "the same two records, whole")
        xs = [out.f32(112 * i + 0x30) for i in range(2)]
        self.assertEqual(xs, [self.places["older"][0], self.places["newer"][0]], "the later in the list paints over the earlier")
        self.assertEqual(bytes(out.data[224:]), bytes(len(out.data) - 224))

    def test_cluster_culling_marks_the_cells_each_decal_reaches(self):
        self.marks_the_cells(self.cull, self.written_back(), "decal", counter=156, capacity=172, words=192, radius=1.5)

    def test_the_grass_culling_reads_the_grass_records(self):
        assert FLATTEN, "shaders/build/kiln_decal_grass.spv is missing"
        blocks = [decal_block(flatten=1.0, half=(1.0, 0.5, 1.0), offset=self.places[k]) for k in ("older", "newer")]
        w = self.w = World([Entry(sim(FLATTEN), depth=0, state_size=P["KD_STATE_SIZE"], params=b) for b in blocks], position=(0.0, 0.0, 0.0))
        w.tick(shuffle=False)
        w.check()
        self.assertEqual(count(w, "grass"), 2)
        # the order of the list does not matter for grass (the factors multiply), so the records go in as they were written
        xs = [w.buf[GRASS].f32(112 * i + 0x30) for i in range(2)]
        self.assertEqual(xs, [self.places["older"][0], self.places["newer"][0]])
        self.marks_the_cells(self.grass_cull, w.buf[GRASS], "grass", counter=160, capacity=176, words=196, radius=3.0)

    def marks_the_cells(self, cull, records, kind, counter, capacity, words, radius):
        n, s, total = self.CELLS, self.SPAN, self.CELLS ** 2
        u = Buffer("shaderData", 208)
        # inverse projection rows (reversed depth 1..0 to 0..20 m ahead), then world to view: x right, z up the screen, down is ahead
        for i, v in enumerate((s, 0, 0, 0, 0, s, 0, 0, 0, 0, -20, 20, 0, 0, 0, 1, 1, 0, 0, 0, 0, 0, 1, 0, 0, -1, 0, self.HEIGHT)):
            u.put_f32(4 * i, v)
        for off, v in ((112, n), (116, n), (120, 1), (124, total), (counter, self.w.draw_counters[kind]), (capacity, 1024), (words, 128)):
            u.put_u32(off, v)
        for off, v in ((128, 1.0), (132, 1.0), (136, 1.0), (144, 1.0), (148, 1.0)):
            u.put_f32(off, v)
        cells, bits = Buffer("cellData", 4 * total), Buffer("decalBits", 128 * total)
        for cell in range(total):
            cull.run({(0, 0): self.w.buf[COUNTERS], (0, 1): cells, (0, 2): bits, (0, 3): records, (0, 4): u}, Buffer("pc", 4), cell)

        size = 2 * s / n

        def reaches(place, x, y):
            return all(lo - radius <= p <= lo + size + radius for p, lo in ((place[0], -s + x * size), (place[2], -s + y * size)))

        seen = set()
        for x in range(n):
            for y in range(n):
                cell = y + x * n
                want = [i for i, k in enumerate(("older", "newer")) if reaches(self.places[k], x, y)]
                seen.update(want)
                with self.subTest(x=x, y=y):
                    self.assertEqual(bits.u32(128 * cell), sum(1 << i for i in want))
                    low, high = (min(want), max(want)) if want else (0xffff, 0)
                    self.assertEqual(cells.u32(4 * cell), high << 16 | low)
        self.assertEqual(seen, {0, 1})


class NoAppend(unittest.TestCase):
    def nothing(self, block, **kw):
        w = world(block, **kw)
        w.tick()
        w.check()
        self.assertEqual(count(w), 0)
        return w

    def test_material_not_loaded(self):
        w = self.nothing(decal_block(material=0))
        self.assertEqual(w.counter(w.active_counter(w.chunks[0])), 1, "still simulating")

    def test_the_games_decals_off(self):
        self.nothing(decal_block(), decal_cap=0)

    def test_capacity_gives_the_slot_back(self):
        w = World([entry(decal_block()), entry(decal_block()), entry(decal_block())], decal_cap=2)
        w.tick()
        w.check()
        self.assertEqual(count(w), 2)

    def test_invisible_or_degenerate(self):
        nan, inf = float("nan"), float("inf")
        for b in (decal_block(color=(1, 1, 1, 0.0)), decal_block(half=(0.0, 1.0, 1.0)), decal_block(half=(1.0, 1.0, 1e-7)),
                  decal_block(half=(nan, 1.0, 1.0)), decal_block(half=(inf, 1.0, 1.0)), decal_block(color=(nan, 1, 1, 1)),
                  decal_block(offset=(inf, 0.0, 0.0)), decal_block(offset=(1e30, 0.0, 0.0))):
            with self.subTest(block=b.hex()[24:]):
                self.nothing(b)

    def test_a_huge_size_is_clamped_to_the_world(self):
        w = world(decal_block(half=(1e30, 1e30, 1e30)))
        w.tick()
        self.assertEqual(count(w), 1)
        self.assertAlmostEqual(record(w)["sphere"][3], 16000.0 * math.sqrt(3.0), delta=1.0)

    def test_black_is_a_colour(self):
        w = world(decal_block(color=(0.0, 0.0, 0.0, 0.5)))
        w.tick()
        self.assertEqual(count(w), 1)
        self.assertEqual(record(w)["color"], (0.0, 0.0, 0.0, 0.5))

    def test_hidden_draws_nothing_but_ages(self):
        w = world(decal_block(lifetime=0.05))
        w.set_instance(flags=1 | 2)   # KI_FLAG_ACTIVE | KI_FLAG_HIDDEN
        for _ in range(5):
            w.tick()
            w.check()
        self.assertEqual(count(w), 0)
        self.assertEqual(w.counter(w.active_counter(w.chunks[0])), 0)

    def test_outside_the_view(self):
        w = world(decal_block())
        up = w.buf[(1, 0)]
        for i in range(5):
            up.put_f32(0x2e0 + i * 16 + 12, 100.0)   # every plane now rejects
        w.tick()
        self.assertEqual(count(w), 0)

    def test_phases(self):
        w = world(decal_block(lifetime=1.0, fade_out=1.0))
        w.tick(phase=1)   # update only: no record
        self.assertEqual(count(w), 0)
        w.tick(phase=2)   # draw only: a record, and no time passes
        a = record(w)["color"][3]
        w.tick(phase=2)
        self.assertEqual(record(w)["color"][3], a)
        self.assertEqual(count(w), 1)


if __name__ == "__main__":
    unittest.main()
