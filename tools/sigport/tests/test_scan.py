# SPDX-License-Identifier: MIT
"""Resolver.scan jumps to a pattern's longest run of fixed bytes with bytes.find. It must give exactly the matches the
pattern's regex gives when it is tried at every position, the first `limit` of them, overlapping ones too: the signature
checks count matches ("2+ matches" turns a strategy down), so a lost or an invented one would change what resolves.

    python3 -I tools/sigport/tests/test_scan.py
"""
import random
import sys
import types
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from sigdb_check import ANCHORS, Resolver, parse


def every_position(rx, n, data, lo, hi, limit):
    """What scan must give: the pattern's regex asked at every start from lo that leaves it wholly before hi."""
    hits = []
    for at in range(max(lo, 0), min(hi, len(data)) - n + 1):
        if len(hits) == limit:
            break
        if rx.match(data, at, hi):
            hits.append(at)
    return hits


def scan(data, rx, lo, hi, limit):
    image = types.SimpleNamespace(img=data, text_va=0, text=data)
    return Resolver(image, {}).scan(rx, lo, hi, limit)


class ScanMatchesEveryPosition(unittest.TestCase):
    def agree(self, pattern, data, lo, hi, limit):
        rx, _, n = parse(pattern)
        self.assertEqual(scan(data, rx, lo, hi, limit), every_position(rx, n, data, lo, hi, limit),
                         f'{pattern!r} in [{lo}, {hi}) limit {limit} over {data.hex()}')

    def test_random_patterns_over_a_small_alphabet(self):
        # few distinct bytes, so that runs repeat, matches overlap and a run's hit is often not a match
        rand = random.Random(27410447)
        for _ in range(6000):
            data = bytes(rand.choice(b'\x48\x8b\x00\x2e\x5c') for _ in range(rand.randrange(0, 90)))
            tokens = []
            for _ in range(rand.randrange(1, 9)):
                kind = rand.randrange(8)
                tokens.append('??' if kind == 0 else '{a:d8}' if kind == 1 and rand.random() < 0.5 else
                              rand.choice(('48', '8B', '00', '2E', '5C')))
            lo = rand.randrange(0, len(data) + 1)
            hi = rand.randrange(lo, len(data) + 12)
            self.agree(' '.join(tokens), data, lo, hi, rand.choice((1, 2, 5)))

    def test_the_run_at_the_start_the_middle_and_the_end(self):
        data = bytes.fromhex('488BC1E8112233444889 488BC1E8AABBCCDD4889 488BC1'.replace(' ', ''))
        for pattern in ('48 8B C1 E8 ?? ?? ?? ??', '?? ?? ?? E8 {f:rel32} 48 89', '?? 8B C1 ?? ?? ?? ?? ?? 48 89',
                        '{a:d32} 48 89', '48 8B C1', '?? ?? ??', '48 ?? C1 ?? 11', 'C1 E8 AA BB CC DD 48 89 48 8B C1'):
            for lo in (0, 1, 3, 10, 11, len(data)):
                for hi in (0, 3, 10, 13, len(data) - 1, len(data), len(data) + 100):
                    for limit in (1, 2, 9):
                        self.agree(pattern, data, lo, hi, limit)

    def test_overlapping_anchors_after_a_wildcard_at_the_section_end(self):
        # Starts 1 and 2 share a fixed byte. The second match ends exactly at hi. Starts 0 and 3 cross a boundary.
        rx, _, _ = parse('?? 41 41')
        self.assertEqual([1, 2], scan(b'AAAAAA', rx, 1, 5, 3))
        self.assertEqual([1], scan(b'AAAAAA', rx, 1, 5, 1))
        self.assertEqual([], scan(b'AAAAAA', rx, 1, 3, 3))

    def test_the_jump_is_in_use(self):
        # without an anchor every test above would pass on the regex alone
        rx, _, n = parse('?? ?? 48 8B C1 E8 ??')
        self.assertEqual(ANCHORS[rx.pattern], (2, bytes.fromhex('488BC1E8'), n))


if __name__ == '__main__':
    unittest.main()
