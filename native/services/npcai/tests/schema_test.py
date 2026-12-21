#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""AI/rule schema and signature guards; no game or compiler needed."""
import json
import unittest
from pathlib import Path

from jsonschema import Draft202012Validator

ROOT = Path(__file__).resolve().parents[4]
DOC = json.loads((ROOT / 'schema/kiln-blocks.schema.json').read_text())


def validator(kind):
    return Draft202012Validator({'$ref': f'#/$defs/{kind}', '$defs': DOC['$defs']})


class SchemaTests(unittest.TestCase):
    def test_companion_premade(self):
        v = validator('ai')
        self.assertTrue(v.is_valid({'like': 'companion', 'sight': 25}))
        self.assertFalse(v.is_valid({'like': 'nobody'}))

    def test_villager_combat_mind(self):
        # A villager without combat takes ai and behaviour too (ab718ef2e2): his side, how far he wanders, his own features, tune, a brain and
        # how it sees, and refs to blocks (the block a ref names is checked at load, NpcCompiler.Civilian.cs). What only an enemy brain does is
        # refused at its field, as Kiln.Blocks refuses it at load; with combat all of it passes.
        v = validator('npc')
        civilian = {'name': 'Tobin', 'body': 'fisher'}
        fighter = dict(civilian, combat={})
        self.assertTrue(v.is_valid(civilian))
        self.assertTrue(v.is_valid(fighter))
        for field, part in [('ai', 'other:guard'), ('ai', {'like': 'still'}),
                            ('ai', {'faction': 'PlayerAlly', 'sight': 20, 'moves': True, 'fights': False, 'roam': {'fromHome': 25},
                                    'enable': 'Roaming', 'tune': {'ActiveNpcState.decisionSetup.sitWeight': '9'}}),
                            ('behaviour', 'other:moves'), ('behaviour', {'brain': 'guard'}),
                            ('behaviour', {'like': 'none', 'attacks': [], 'rules': [], 'phases': [], 'brain': 'greeter',
                                           'perception': {'occlusion': 'voxels'}})]:
            with self.subTest(both=field, part=part):
                self.assertTrue(v.is_valid({**civilian, field: part}))
                self.assertTrue(v.is_valid({**fighter, field: part}))
        jab = {'name': 'jab', 'sequence': '8b1ad2c9-5e0c-4c5f-9c43-2a1de04b3f11', 'range': 3}
        for field, part in [('ai', {'like': 'companion', 'aggro': 12}), ('ai', {'fights': True}), ('ai', {'leash': 30}),
                            ('ai', {'flee': {'below': 0.2}}), ('ai', {'relations': {'Vukah': 'neutral'}}), ('ai', {'pickTarget': 'nearest'}),
                            ('ai', {'roam': {'min': 2, 'fromHome': 25}}), ('behaviour', {'like': 'vukah-melee'}),
                            ('behaviour', {'rules': [{'when': [{'inCombat': True}], 'do': [{'flee': True}]}]}),
                            ('behaviour', {'attacks': [jab]}), ('behaviour', {'pickAttack': 'jabs'})]:
            with self.subTest(combat=field, part=part):
                self.assertTrue(v.is_valid({**fighter, field: part}))
                self.assertFalse(v.is_valid({**civilian, field: part}))
        self.assertTrue(v.is_valid(dict(fighter, ai='guard', behaviour='moves')))
        for invalid in [{'ai': {'sight': -1}}, {'behaviour': {'brain': 5}}, {'behaviour': ''}, {'ai': None}]:
            self.assertFalse(v.is_valid({**fighter, **invalid}), invalid)

    def test_villager_in_a_block_file(self):
        schema = Draft202012Validator(DOC)
        npc = {'name': 'Tobin', 'body': 'fisher', 'was': 'tobin', 'talk': 'greet',
               'combat': {'brain': 'companion', 'styles': ['swordAndShield']},
               'ai': 'guard', 'behaviour': 'library:moves'}
        pack = {'format': 1, 'ais': {'guard': {'like': 'companion', 'sight': 25}},
                'npcs': {'renamed': npc, 'neighbor': {'name': 'Eli', 'body': 'villager'}}}
        schema.validate(pack)
        for bad in [None, False, {'brain': 'unknown'}, {'styles': []}, {'ai': 'guard'}]:
            with self.subTest(combat=bad):
                npc['combat'] = bad
                self.assertFalse(schema.is_valid(pack))
        del npc['combat']
        schema.validate(pack)  # refs: the block a ref names is checked at load
        npc['ai'] = {'like': 'companion', 'sight': 25}
        self.assertFalse(schema.is_valid(pack))  # the same written in: refused at its field
        npc['ai'] = {'faction': 'PlayerAlly', 'roam': {'fromHome': 25}}
        schema.validate(pack)
        del npc['ai'], npc['behaviour']
        schema.validate(pack)

    def test_actions(self):
        v = validator('action')
        for valid in [ {'flee': True}, {'on': 'self', 'apply': 'chilled'}, {'summon': 'imp'},
                       {'summon': {'creature': 'imp', 'count': 16, 'seconds': 86400, 'side': 'own'}},
                       {'play': '11111111-1111-1111-1111-111111111111', 'wait': True}, {'type': 'PauseAction'}, {'type': 'SetImmuneAction', 'immune': True} ]:
            self.assertTrue(v.is_valid(valid), valid)
        for invalid in [ {'flee': False}, {'summon': None}, {'summon': {'creature': ' '}},
                         {'summon': {'creature': 'x', 'count': 1.5}}, {'summon': {'creature': 'x', 'count': 17}},
                         {'summon': {'creature': 'x', 'seconds': -1}}, {'heal': .1, 'summon': 'x'},
                         {'apply': None}, {'heal': 2}, {'pause': [None, 1]}, {} ]:
            self.assertFalse(v.is_valid(invalid), invalid)

    def test_conditions(self):
        v = validator('condition')
        for valid in [{'inCombat': False}, {'state': ['Combat']}, {'enemiesNear': [2, 10]},
                      {'alliesNear': {'within': 10}}, {'summonsBelow': 0}, {'healthBelow': .5}, {'not': {'inCombat': True}}, {'type': 'RandomChanceConstrain', 'chance': .5}]:
            self.assertTrue(v.is_valid(valid), valid)
        for invalid in [{'summonsBelow': 1.5}, {'enemiesNear': [-1, 10]}, {'state': '999'},
                        {'chance': .1, 'hasTarget': True}, {'state': []}, {'hitWithin': None}, {'not': None}]:
            self.assertFalse(v.is_valid(invalid), invalid)

    def test_scoped_sample_and_test_blocks(self):
        validator = Draft202012Validator(DOC)
        for directory in ('mods/tests/npcai-test/blocks', 'mods/samples/CreatureAi/blocks'):
            for path in (ROOT / directory).glob('*.json'):
                errors = list(validator.iter_errors(json.loads(path.read_text())))
                self.assertEqual([], errors, str(path))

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
