# SPDX-License-Identifier: MIT
"""Anchors for the viewing client's ranged hand, offline on the two 1.0 build records."""
import json
from pathlib import Path

SIGDB = Path(__file__).resolve().parents[4] / 'sigdb'


def check(side, build, exe):
    def load(area):
        return json.loads((SIGDB / area / side / (exe + '.json')).read_text(encoding='utf-8'))

    record, types, programs = load('builds'), load('types'), load('programs')
    assert record['steam_build'] == build and record['sha256'] == types['exe_sha256'] == programs['exe_sha256'] == exe
    assert all(int(record['symbols'][key], 0) for key in ('SimStep', 'GetComponent', 'rules/ComponentUsage'))
    by_name = {t['qualifiedName']: t for t in types['types']}

    def shape(name, size, **fields):
        entry = by_name['keen::' + name]
        assert entry['size'] == size, name
        actual = {f['name']: f['offset'] for f in entry['fields']}
        assert fields.items() <= actual.items(), (name, actual)
        return int(entry['hash'], 0)

    def enum(name, start, *members):
        entry = by_name['keen::' + name]
        assert entry['size'] == 1
        values = {v['name']: v['value'] for v in entry['values']}
        assert [values[k] for k in members] == list(range(start, start + len(members))), name

    nrw = shape('ecs::NetworkRangedWeapon', 112, currentState=0, weaponParameters=8, stateStartTime=40, weaponInstance=48)
    assert nrw == 0x959918c4
    shape('ranged_weapon::WeaponParameters', 32, weaponType=0)
    shape('ItemInstanceInfo', 20, itemId=8)
    shape('ecs::SlotSelection', 216, actionbarEntityIds=160, actionItem=168, actionbarSlotSelection=192)
    shape('ActionbarSlotSelection', 1, index=0)
    shape('ecs::EquipmentAnimationSets', 2, primaryAnimationSet=0)
    shape('ecs::Inventory', 96, slots=0)
    shape('ItemStack', 12, id=0, data=4)
    shape('ItemData', 8, count=0)
    shape('ecs::TeleportCount', 16, counter=0)
    enum('ranged_weapon::State', 0, 'Holster', 'Aim', 'AimAndCharge', 'Fire', 'FireEaseOut')
    enum('ranged_weapon::WeaponType', 0, 'Bow', 'Staff', 'Wand')
    enum('PrimaryAnimationSet', 5, 'Bow', 'Staff', 'Wand')

    # The scheduler's replication test in docs/re/network.md, applied to this build's own access lists.
    usage = {}
    for p in programs['programs']:
        client = p['flags'] & 1
        for group in ('read', 'read_opt', 'with', 'other_read', 'write', 'write_opt', 'other_write', 'other_write_unser'):
            for component in p['lists'].get(group, []):
                bit = 2 if 'write' in group else 1
                usage[component] = usage.get(component, 0) | (bit if client else bit << 3)
    for name in ('NetworkRangedWeapon', 'EquipmentAnimationSets', 'SlotSelection', 'Inventory', 'TeleportCount'):
        assert usage[name] & 0x11 == 0x11, (name, usage[name])
    readers = {p['name']: p for p in programs['programs']}
    viewer = readers['client_player_ranged_weapon']
    authority = readers['server_player_ranged_weapon']
    assert viewer['flags'] & 1 and viewer['lists']['read'] == ['NetworkRangedWeapon']
    assert not authority['flags'] & 1 and {'NetworkRangedWeapon', 'SlotSelection'} <= set(authority['lists']['write'])
    if side == 'client':
        assert all(record['features'][f] for f in ('characters.client_players', 'client.local_player', 'tick',
                                                   'world.lifecycle', 'singletons'))
        for key, value in {'hash': nrw, 'size': 112, 'state': 0, 'type': 8, 'item': 56, 'start': 40}.items():
            assert int(record['constants']['client/nrw.' + key], 0) == value
        for key, value in {'players/roster.stride': 160, 'players/roster.account': 8, 'players/roster.bytes': 2560,
                           'client.local_player.entity': 4, 'world.storage': 0xe195c0}.items():
            assert int(record['constants'][key], 0) == value
    else:
        assert not record['features'].get('characters.client_players')
        assert 'client/nrw.state' not in record['constants']
    print('PASS ranged sigdb', side, build, 'fields, enums, replication, client boundary')


check('client', 27410447, '189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478')
check('server', 27410843, '8fbc801bcbe6645cf0a37f8f98a7d9352e475506bb7118640f55e9037814a427')
