#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Map identity gating and, with KILN_CLIENT_EXE, the game's MapEntry writer (read-only)."""
import hashlib
import json
import os
from pathlib import Path
import sys
import unittest

ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / 'tools/sigport'))
from peimg import Image  # noqa: E402
from sides import merged  # noqa: E402
from sigdb_check import Pdata, Resolver, operand_value, parse  # noqa: E402


class IdentityContract(unittest.TestCase):
    def test_client_only_and_explicit_field(self):
        d = json.loads((ROOT / 'sigdb/symbols/client.d/markers-map-identity.json').read_text())
        self.assertEqual(d['side'], 'client')
        self.assertEqual(d['constants']['markers/entry.entity']['value'], 0)
        f = d['features']['markers.game_identity']
        self.assertEqual(set(f['constants']), {'markers/entry.entity', 'markers/entry.size'})
        self.assertEqual(set(f['symbols']), {'@markers/Entry', '@markers/EntryStride', '@markers/EntryType'})

    def test_only_previously_measured_entry_builds(self):
        d = json.loads((ROOT / 'sigdb/symbols/client.d/markers-map-identity.json').read_text())
        old = json.loads((ROOT / 'sigdb/symbols/client.d/map-native.json').read_text())
        q = d['features']['markers.game_identity']['qualification']
        measured = old['features']['markers.game_visibility']['qualification']['builds']
        self.assertEqual(q['side'], 'client')
        self.assertEqual(q['level'], 'static')
        self.assertEqual({(b['exe_sha256'], b['steam_build']) for b in q['builds']},
                         {(b['exe_sha256'], b['steam_build']) for b in measured})
        for b in q['builds']:
            self.assertEqual(b['constants'], {'markers/entry.entity': 0, 'markers/entry.size': 160})

    @unittest.skipUnless(os.environ.get('KILN_CLIENT_EXE'), 'set KILN_CLIENT_EXE to a measured client')
    def test_entity_store_in_the_map_entry_writer(self):
        exe = Path(os.environ['KILN_CLIENT_EXE'])
        image = Image(exe)
        sha = hashlib.sha256(exe.read_bytes()).hexdigest()
        doc = merged(ROOT / 'sigdb/symbols/client.json')
        name = 'markers.game_identity'
        feature = doc['features'][name]
        rows = [b for b in feature['qualification']['builds'] if b['exe_sha256'] == sha]
        self.assertEqual(len(rows), 1, sha)
        # Keep this scan local to the three entry guards and the independent entity accessor.
        symbols = feature['symbols'] + ['world/CurrentEntityId']
        resolver = Resolver(image, {
            'symbols': {n: doc['symbols'][n] for n in symbols},
            'constants': {n: doc['constants'][n] for n in feature['constants']},
            'features': {name: feature},
        })
        syms, consts, features = resolver.run()
        self.assertTrue(features[name])
        self.assertTrue(syms['world/CurrentEntityId']['ok'])
        for key, value in rows[0]['constants'].items():
            self.assertEqual(consts[key]['value'], value, key)

        # The entity field has no displacement to capture. The same RSI receives the u32
        # returned by CurrentEntityId at +0, a second key at +4 and the marker tag at +8.
        tag_pattern = doc['symbols']['@markers/Entry']['find'][0]['pattern']
        tag, = resolver.scan(parse(tag_pattern)[0], resolver.text_lo, resolver.text_hi)
        self.assertEqual(image.img[tag:tag + 3], bytes.fromhex('89 46 08'))
        begin = Pdata(image).begin(tag)
        self.assertIsNotNone(begin)
        writer = '49 8B CC E8 ?? ?? ?? ?? 48 8D 55 ?? 8B 08 89 0E 49 8B CC E8 ?? ?? ?? ?? 8B 08 89 4E 04'
        site, = resolver.scan(parse(writer)[0], begin, tag)
        self.assertEqual(operand_value(image, site + 4, 'rel32'), syms['world/CurrentEntityId']['rva'])
        self.assertNotEqual(operand_value(image, site + 20, 'rel32'), syms['world/CurrentEntityId']['rva'])
        print(f"client {rows[0]['steam_build']} ({sha[:8]}): entity store {site + 14:#x}, tag store {tag:#x}")

    def test_service_requires_qualified_identity_and_optional_name(self):
        source = (ROOT / 'native/services/markers/surfaces.cpp').read_text()
        self.assertIn('qualified/markers.game_identity', source)
        self.assertIn('constant("markers/entry.entity", &entity)', source)
        self.assertIn('g_layout.entity = g_game_identity ? entity : -1', source)
        self.assertIn('qualified/map.hover', source)
        self.assertIn('constant("map/entry.loca", &name_loca)', source)
        self.assertIn('!g_game_on || !g_game_identity', source)

    def test_old_rows_unchanged_new_slot_at_tail(self):
        header = (ROOT / 'native/core/abi/services/kiln_markers_map.h').read_text()
        self.assertLess(header.index('KILN_CALL* game_rows)'), header.index('KILN_CALL* game_rows_detail)'))
        self.assertIn('sizeof(KilnMarkerGameRow) == 48', header)
        self.assertIn('offsetof(KilnMarkersMapApi, game_rows_detail) == 32', header)


if __name__ == '__main__':
    unittest.main()
