#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The AI hooks' signatures: all five entries, for both sides. What the blocks schema takes: schema/tests/npcai_blocks.mjs."""
import json
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[4]


class Signatures(unittest.TestCase):
    def test_service_patterns_describe_all_five_entry_hooks(self):
        expected = {f'npcai/Faction{x}' for x in ('Hostile', 'HostileValue', 'Friend', 'FriendOpt', 'FriendValue')}
        for side in ('server', 'client'):
            doc = json.loads((ROOT / f'sigdb/symbols/{side}.d/npcai.json').read_text())
            self.assertEqual(expected, set(doc['symbols']))
            for symbol in doc['symbols'].values():
                for strategy in symbol['find']:
                    self.assertNotIn('offset', strategy)  # callback arguments are entry registers
                    self.assertGreater(len(strategy['pattern'].split()), 24)


if __name__ == '__main__':
    unittest.main()
