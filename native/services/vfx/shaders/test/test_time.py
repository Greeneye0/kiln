# SPDX-License-Identifier: MIT
"""A particle's "time": "speed" (KE_FLAG_SPEED_TIME): the emitter's clock runs at the play's speed. Kiln's emitter on the CPU through spvsim. No game.

    python3 native/services/vfx/shaders/test/test_time.py -v
"""
import sys
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))

from harness import World, emitter_block, sprite_block  # noqa: E402
from test_starter import PlayParameters, pair  # noqa: E402

born = PlayParameters.born


def world(speed_time=True, life=0.04, max_count=64, **emitter):
    return World(pair(emitter_block(speed_time=speed_time, **emitter), sprite_block(life=(life, life)), max_count))


def births(w, ticks, speed=None, age=0.0):
    """Particles born in each tick. Without a speed the instance has no play parameters."""
    if speed is not None:
        w.set_play(speed=speed, age=age)
    out = []
    for _ in range(ticks):
        w.tick()
        w.check()
        out.append(born(w))
    return out


def beats(seen):
    return [i for i, n in enumerate(seen) if n]


LOOP = dict(duration=0.2, delay=0.1, burst=2, loop=True)     # 12 ticks each, after 6


class SpeedTime(unittest.TestCase):
    def test_real_time_does_not_follow_the_speed(self):
        plain = births(world(False, **LOOP), 40)
        self.assertEqual(beats(plain), [5, 17, 29])
        for speed in (0.0, 0.5, 2.0):
            self.assertEqual(births(world(False, **LOOP), 40, speed), plain, f"speed {speed}")

    def test_at_speed_one_both_clocks_are_the_same(self):
        for emitter in (LOOP, dict(rate=50.0, duration=0.3), dict(burst=3, duration=0.001, delay=0.05)):
            self.assertEqual(births(world(True, **emitter), 40, 1.0), births(world(False, **emitter), 40, 1.0), emitter)
            self.assertEqual(births(world(True, **emitter), 40), births(world(False, **emitter), 40), "a start without play parameters")

    def test_delay_and_loops_follow_the_speed(self):
        self.assertEqual(beats(births(world(**LOOP), 60, 0.5)), [11, 35, 59])
        self.assertEqual(beats(births(world(**LOOP), 24, 2.0)), [2, 8, 14, 20])

    def test_a_rate_gives_the_same_number_in_another_time(self):
        for speed, last in ((0.5, 60), (1.0, 30), (2.0, 15), (7.0, 4), (16.0, 1)):
            seen = births(world(rate=60.0, duration=0.5), 80, speed)
            self.assertAlmostEqual(sum(seen), 30, delta=1, msg=f"speed {speed}")
            self.assertAlmostEqual(beats(seen)[-1], last, delta=2, msg=f"speed {speed}")
        self.assertAlmostEqual(sum(births(world(rate=100.0, duration=0.2, delay=0.1), 20, 16.0)), 20, delta=1, msg="all of it in one or two ticks")
        plain = sum(births(world(False, rate=60.0), 30))
        self.assertAlmostEqual(sum(births(world(rate=60.0), 30, 2.0)), 2 * plain, delta=1, msg="without an end twice as many")

    def test_at_speed_zero_the_clock_stands_still(self):
        w = world(rate=60.0, burst=3, duration=0.2)
        self.assertEqual(births(w, 30, 0.0), [3] + [0] * 29, "a burst without a delay comes, and nothing after it")
        self.assertEqual(w.counter(w.active_counter(w.chunks[0])), 1, "the emitter waits")
        seen = births(w, 30, 1.0)
        self.assertAlmostEqual(sum(seen), 12, delta=1, msg="then it goes on where it was")
        self.assertEqual(w.counter(w.active_counter(w.chunks[0])), 0, "and ends")
        self.assertEqual(sum(births(world(burst=3, duration=0.001, delay=0.05), 30, 0.0)), 0, "a burst after a delay does not come")

    def test_a_change_of_speed_moves_nothing_that_has_been(self):
        w = world(**LOOP)
        self.assertEqual(beats(births(w, 12, 1.0)), [5])         # 6 of the loop's 12 ticks have passed
        self.assertIn(beats(births(w, 20, 0.5)), ([11], [12]), "the other 6 take 12 at half speed")
        w = world(**LOOP)
        births(w, 12, 1.0)
        self.assertEqual(beats(births(w, 6, 2.0)), [2], "and 3 at double speed")

    def test_many_loops_in_one_tick_are_one_burst_and_leave_no_debt(self):
        w = world(duration=0.05, burst=1, loop=True)  # 3 ticks a loop; at speed 16 a tick holds more than 5
        self.assertEqual(births(w, 10, 16.0), [2] + [1] * 9, "the first tick has the burst at the start, too")
        after = births(w, 12, 1.0)
        self.assertLessEqual(sum(after), 5)
        self.assertEqual(set(b - a for a, b in zip(beats(after), beats(after)[1:])), {3}, "back on its beat at once")

    def test_a_late_start_is_as_far_as_the_speed_brought_it(self):
        # 1 s into its life at speed 0.5 is 0.5 s on the emitter's clock: 0.1 s before the burst, which take 12 ticks
        self.assertIn(beats(births(world(burst=2, duration=0.001, delay=0.6), 20, 0.5, age=1.0))[0], (11, 12))
        self.assertEqual(sum(births(world(burst=2, duration=0.001, delay=0.4), 20, 0.5, age=1.0)), 0, "that burst has been")


if __name__ == "__main__":
    unittest.main()
