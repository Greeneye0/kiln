# SPDX-License-Identifier: MIT
"""Kiln's decal module (kiln_decal.spv), run on the CPU through spvsim, or on a real GPU with --device. No game.

    python3 native/services/vfx/shaders/test/test_decal.py -v
    python3 native/services/vfx/shaders/test/test_decal.py --device NVIDIA -v     (needs shaders/gpu/build.sh)

The record is the game's keen::ForwardDecalData (112 B) on list 35 with {key, index} on list 36, as the game's decal modules write it.
What this can't show: whether the game draws the record (the real DeferredLighting test and a client do).
"""
import math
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

from harness import DECALS, DECAL_SORT, P, Entry, World, decal_block  # noqa: E402
from spvsim import Sim  # noqa: E402
from kfc.spirv import Module  # noqa: E402
from kfc.vfx import check_module  # noqa: E402

BUILD = HERE.parent / "build"
DECAL = (BUILD / "kiln_decal.spv").read_bytes() if (BUILD / "kiln_decal.spv").is_file() else b""

SHARED = {}


def sim(code):
    return SHARED.setdefault(code, Sim(code))


if DEVICE:
    import gpu  # noqa: E402

    GPU = gpu.start(DEVICE, [DECAL])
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


def count(w):
    return w.counter(w.draw_counters["decal"])


def record(w, i=0):
    """ForwardDecalData as the GPU left it."""
    b = w.buf[DECALS]
    o = 112 * i
    f = lambda off, n: tuple(b.f32(o + off + 4 * k) for k in range(n))
    return dict(rows=[f(16 * r, 4) for r in range(3)], sphere=f(0x30, 4), color=f(0x40, 4), emissive=f(0x50, 4),
                material=b.u32(o + 0x60), normal_fade=b.f32(o + 0x64), layer_mask=b.u32(o + 0x68), composition=b.u32(o + 0x6c))


def sort_entry(w, i=0):
    s = w.buf[DECAL_SORT]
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
