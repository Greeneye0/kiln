# SPDX-License-Identifier: MIT
"""The play parameter `age` (KX_AGE): an effect started that many seconds into its life. Kiln's emitter, light and decal modules on the CPU through
spvsim. No game.

    python3 native/services/vfx/shaders/test/test_age.py -v
"""
import hashlib
import math
import struct
import sys
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[4]
sys.path.insert(0, str(HERE))
sys.path.insert(0, str(ROOT / "tools/kfc"))

from harness import GRASS, GRASS_SORT, KU, LIGHTS, P, UPDATE, World, decal_block, emitter_block, light_block, sprite_block  # noqa: E402
from test_decal import count as decals, record, sort_entry, world as decal_world  # noqa: E402
from test_starter import light_only, pair  # noqa: E402

# What the emitter, the sprite and the light wrote with the modules as they were before `age` existed, taken from a run of this file against them: without
# play parameters, and with Kiln's block at its defaults. With `age` 0 today's modules write the same bytes.
BEFORE = {"particles": {None: "5ceafb12a6ee363d85b09a58c197e5f9147c290fb73112c1b35a9c339ce07e71",
                        0.0: "bc698c9d8d01ef6a4e3abb759f12809b3b9c3e3069971ac41fc5992af8732d89"},
          "light": {None: "408e2e3f2b43d4e25d1e02e1303b5fbd08546c73dc8eddc50d7e60a017812093",
                    0.0: "0f6b1bd25c70984c2b94ca5c63375d5a63f3b0091c6b268ea4c08b7ecb8a11e1"}}


# What the test's world has got since BEFORE was taken: the grass list of the decals and its two words in the settings. No module here writes them.
LATER = {GRASS, GRASS_SORT}
LATER_SETTINGS = (KU["grass_cap"], KU["grass_count"])


def digest(w, ticks):
    h = hashlib.sha256()
    for n in range(ticks):
        if n == ticks * 2 // 3:
            w.set_instance(flags=0)   # stopped: the fades and the draining run too
        w.tick()
        for key in sorted(w.buf, key=str):
            data = bytearray(w.buf[key].data)
            if key in LATER:
                assert not any(data), f"{key}: an effect without a decal wrote the grass list"
                continue
            if key == UPDATE:
                for at in LATER_SETTINGS:
                    data[at:at + 4] = bytes(4)
            h.update(str(key).encode())
            h.update(data)
    return h.hexdigest()


def particles(age=None, life=(0.3, 0.6), **emitter):
    w = World(pair(emitter_block(**emitter), sprite_block(life=life, speed=(1.0, 2.0), size=[0.2] * 8, color=[(1.0, 0.5, 0.2)] * 8)),
              position=(1.0, 2.0, 3.0))
    if age is not None:
        w.set_play(age=age)
    return w


def spawned_per_tick(w, ticks):
    """How many particles each tick started."""
    out, before = [], 0
    child = w.chunks[1]
    total = 0
    for _ in range(ticks):
        free = w.counter(child.counter_free)
        w.tick()
        w.check()
        total = free - w.counter(child.counter_free)
        out.append(max(total, 0))
    return out


class Unchanged(unittest.TestCase):
    def test_age_zero_particles_are_byte_identical(self):
        for age in (None, 0.0):
            with self.subTest(age):
                self.assertEqual(digest(particles(age, duration=0.5, delay=0.05, rate=40, burst=6, loop=True), 90), BEFORE["particles"][age])

    def test_age_zero_light_is_byte_identical(self):
        for age in (None, 0.0):
            with self.subTest(age):
                w = World(light_only(light_block(lifetime=0.8, fade_in=0.2, fade_out=0.3, brightness=2.0)), position=(1.0, 2.0, 3.0))
                if age is not None:
                    w.set_play(age=age)
                self.assertEqual(digest(w, 60), BEFORE["light"][age])


class Emitter(unittest.TestCase):
    def test_a_burst_that_has_passed_does_not_come_back(self):
        w = particles(1.0, duration=0.001, burst=24)
        self.assertEqual(sum(spawned_per_tick(w, 10)), 0)
        self.assertEqual(w.counter(w.active_counter(w.chunks[0])), 0, "the emitter has finished")

    def test_a_delayed_burst_still_to_come_comes_that_much_sooner(self):
        seen = spawned_per_tick(particles(0.2, duration=0.001, delay=0.5, burst=8), 30)
        first = next(i for i, n in enumerate(seen) if n)
        self.assertIn(first, (17, 18), "0.3 s after the start")
        self.assertEqual(sum(seen), 8)

    def test_a_rate_runs_for_what_is_left_of_its_duration(self):
        # particles that outlive the run, so that none dies in a tick it is counted in
        seen = spawned_per_tick(particles(0.5, life=(5.0, 5.0), duration=1.0, rate=60), 60)
        self.assertTrue(28 <= sum(seen) <= 31, seen)

    def test_a_loop_starts_where_it_would_be_without_a_salvo(self):
        seen = spawned_per_tick(particles(10.25, duration=1.0, burst=8, loop=True), 120)
        bursts = [i for i, n in enumerate(seen) if n]
        self.assertEqual(sum(seen), 16, seen)
        self.assertIn(bursts[0], (43, 44, 45), "the next loop begins 0.75 s in")
        self.assertIn(bursts[1] - bursts[0], (60, 61))

    def test_age_without_kilns_block_or_not_a_number_is_ignored(self):
        for age, magic in ((5.0, False), (math.nan, True), (math.inf, True), (-3.0, True)):
            with self.subTest(age=age, magic=magic):
                w = particles(None, duration=0.001, burst=4)
                w.set_play(age=age, magic=magic)
                w.tick()
                self.assertEqual(len(w.draws()), 4)


class Light(unittest.TestCase):
    def colour(self, w):
        if not w.counter(w.draw_counters["light"]):
            return 0.0
        return struct.unpack("<e", struct.pack("<H", w.buf[LIGHTS].u32(16) >> 16))[0]   # red

    def test_it_is_as_faded_as_it_would_be_by_now(self):
        w = World(light_only(light_block(lifetime=1.0, fade_out=0.5, brightness=1.0, color=(1, 1, 1))))
        w.set_play(age=0.75)
        w.tick()
        self.assertAlmostEqual(self.colour(w), (1.0 - 0.75 - 1 / 60) / 0.5, 2)

    def test_past_its_lifetime_it_never_shows(self):
        w = World(light_only(light_block(lifetime=0.5)))
        w.set_play(age=2.0)
        w.tick()
        self.assertEqual(self.colour(w), 0.0)


class Decal(unittest.TestCase):
    def test_it_is_as_faded_as_it_would_be_by_now(self):
        w = decal_world(decal_block(lifetime=1.0, fade_out=0.5, fade_in=0.2))
        w.set_play(age=0.75)
        w.tick()
        self.assertAlmostEqual(record(w)["color"][3], (1.0 - 0.75 - 1 / 60) / 0.5, 3)

    def test_past_its_lifetime_it_never_shows(self):
        w = decal_world(decal_block(lifetime=0.5))
        w.set_play(age=0.5)
        w.tick()
        w.check()
        self.assertEqual(decals(w), 0)
        self.assertEqual(w.counter(w.active_counter(w.chunks[0])), 0)

    def test_it_sorts_by_its_age_so_a_late_player_sees_the_same_order(self):
        old, new = decal_world(), decal_world()
        old.set_play(age=30.0)
        old.tick()
        new.tick()
        self.assertLess(sort_entry(old)[0], sort_entry(new)[0], "the older decal stays below")
        self.assertLessEqual(abs((0x3ffff - (sort_entry(old)[0] >> 14)) - 30 * 60), 2)
        self.assertEqual(sort_entry(new)[0], 0xFFFFC000)


if __name__ == "__main__":
    unittest.main()
