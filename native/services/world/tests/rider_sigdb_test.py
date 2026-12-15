#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Check dedicated and hosted rider prerequisites on the previous release and Hotfix 9.

    python3 -I native/services/world/tests/rider_sigdb_test.py
    python3 -I native/services/world/tests/rider_sigdb_test.py --binaries DIR --fptool PATH

DIR holds <side>-<Steam build>/enshrouded[_server].exe. Static reads only. The optional
binary check requires all four copies and the core's kiln-fptool (tools/sigport/fptool/build.sh).
This checks prerequisites only. Mortal rider admission remains a separate decision.
"""
import argparse
import hashlib
import json
from pathlib import Path
import struct
import sys

ROOT = Path(__file__).resolve().parents[4]
sys.path[:0] = [str(ROOT / 'tools' / name) for name in ('sigport', 'typegen', 'kfc')]
import catalog  # noqa: E402
from sides import merged  # noqa: E402

DB = ROOT / 'sigdb'
BUILDS = {
    'server': {
        27235125: '41bef0566eefafc2c40e44d40d3c95249c718958f11a4677980a063e9fa35ea3',
        27410843: '8fbc801bcbe6645cf0a37f8f98a7d9352e475506bb7118640f55e9037814a427',
    },
    'client': {
        27234833: '598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6',
        27410447: '189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478',
    },
}
FALL = 'world.rider_fall_guard'
REALM = 'world.rider_realm'
TELEPORT = 'world.rider_teleport'
PINS = {
    FALL: {'combat/fall.frame': 176, 'combat/fall.pct': 12, 'combat/fall.pct2': 12},
    REALM: {'queries/grid.realms': 7160, 'queries/grid.realm_count': 7168, 'queries/realm.stride': 14448,
            'riderRealm/collider.physics': 416, 'riderRealm/queries.world_thread_realm': 0,
            'riderRealm/actor.contract': 0x1e83c1df, 'riderRealm/movement.contract': 0x919cf345},
    TELEPORT: {'world/teleport.applied': 72, 'world/teleport.target_entity': 56, 'world/teleport.find_ground': 73},
}
TAPS = ('combat/FallCheck', 'combat/FallStore')
REMOVE = '@world/GuardedTeleportRemoveOnly'
UPDATE = 'world/GuardedTeleportUpdate'


def definitions(side):
    """Keep the three gates, their dependencies and the producers of their captured constants."""
    doc = merged(DB / f'symbols/{side}.json')
    features = {k: doc['features'][k] for k in (*PINS, *doc['features'][REALM]['requires'])}
    names = {'@world/teleport.remove', 'world/RegisterProgram', 'queries/ColliderVolume', 'SimStep', 'GetComponent',
             'GetEntityTransform', 'GetTemplateComponent', 'SpawnWrapper'}
    for f in features.values():
        names.update(f.get('symbols', []))
    return dict(features=features, constants=doc['constants'], sites=doc['sites'],
                symbols={k: v for k, v in doc['symbols'].items() if k in names})


def check_record(side, build, digest, doc):
    record = json.loads((DB / f'builds/{side}/{digest}.json').read_text())
    assert record['verified'] and (record['side'], record['sha256'], record['steam_build']) == (side, digest, build)
    features = doc['features']
    assert {*TAPS, 'combat/FallEntityId', 'world/CurrentEntityId'} <= set(features[FALL]['symbols'])
    assert {'world.lifecycle', 'tick.wait_jobs', 'queries.voxel_ray'} <= set(features[REALM]['requires'])
    assert {UPDATE, REMOVE} <= set(features[TELEPORT]['symbols'])
    for feature, pins in PINS.items():
        definition = features[feature]
        assert set(pins) == set(definition['constants']), feature
        for name in (feature, *definition.get('requires', [])):
            assert record['features'][name], (build, name)
            assert not any(h.get('feature') == name for h in record.get('holds', [])), (build, name)
        assert all(int(record['constants'][k], 16) == v for k, v in pins.items()), (build, feature)
        entries = [b for b in definition['qualification']['builds'] if b['exe_sha256'] == digest]
        if side == 'server':
            assert len(entries) == 1 and entries[0]['steam_build'] == build, (build, feature)
            assert entries[0]['constants'] == pins, (build, feature)
        else:
            assert not entries, 'hosted grants belong in the client build record'
            assert record['qualified'][feature]['level'] == 'static', (build, feature)
    programs = json.loads((DB / f'programs/{side}/{digest}.json').read_text())
    assert programs['exe_sha256'] == digest
    rows = {p['name']: p for p in programs['programs']}
    for name, expected in [('resolve_actor_collider', PINS[REALM]['riderRealm/actor.contract']),
                           ('movement_collider', PINS[REALM]['riderRealm/movement.contract']),
                           ('fall_damage_infliction', 0x93d4eec8), ('teleport', 0xf4eefacb)]:
        assert rows[name]['update'] and int(catalog.contract(rows[name]), 16) == expected, (build, name)
    assert 'Teleport' in rows['teleport']['lists']['write']
    print(f'PASS {side} {build} exact grants, rider measurements and stock program contracts')
    return record


def check_binary(exe, record, doc, fptool):
    from kfc.refl import extract
    from peimg import Image
    from sigdb_check import Resolver, check_sites, parse

    assert hashlib.sha256(exe.read_bytes()).hexdigest() == record['sha256'], exe
    image = Image(exe)
    resolver = Resolver(image, doc)
    symbols, constants, features = resolver.run()
    for feature, pins in PINS.items():
        assert features[feature] and all(features[f] for f in doc['features'][feature].get('requires', [])), feature
        assert all(constants[k]['value'] == v for k, v in pins.items()), feature
    assert constants['queries/volume.physics']['value'] == PINS[REALM]['riderRealm/collider.physics']
    for name in (*TAPS, UPDATE, 'world/CurrentEntityId'):
        assert symbols[name]['rva'] == int(record['symbols'][name], 16), name
    assert symbols['combat/FallEntityId']['rva'] == symbols['world/CurrentEntityId']['rva']
    # Link the matched sites to the game's actual server program registrations.
    programs = {}
    for site, _ in catalog.registrations(image, symbols['world/RegisterProgram']['rva']):
        descriptor = catalog.descriptor_at(image, site)
        row = catalog.read_descriptor(image, descriptor)
        name = row['name']
        if name in ('fall_damage_infliction', 'teleport', 'resolve_actor_collider', 'movement_collider'):
            assert name not in programs and row['update']
            programs[name] = struct.unpack_from('<Q', image.img, descriptor + 16)[0] - image.base
            if name in ('resolve_actor_collider', 'movement_collider'):
                which = 'movement' if name == 'movement_collider' else 'actor'
                assert int(row['contract'], 16) == constants[f'riderRealm/{which}.contract']['value']
    assert len(programs) == 4 and programs['teleport'] == symbols[UPDATE]['rva']
    assert [symbols[k]['rva'] - programs['fall_damage_infliction'] for k in TAPS] == [0xe0, 0x3d3]
    sites = {'sites': {k: doc['sites'][k] for k in TAPS}}
    results, bad = check_sites(sites, resolver, symbols, constants, exe, fptool)
    assert not bad and all(results[k]['verdict'] == 'match' for k in TAPS), results
    # The remove-only check must be in the guarded update, before ordinary movement.
    probe, = doc['symbols'][REMOVE]['find']
    assert probe['scope']['symbol'] == UPDATE
    start = symbols[UPDATE]['rva']
    assert resolver.scan(parse(probe['pattern'])[0], start, start + probe['scope']['size']) == [start + 0xfd]

    types = {t['name']: t for t in extract(exe)['types']}
    for name, size, expected in [
        ('DynamicFallDamage', 16, {'wasFalling': (0, 1), 'resetFallAltitudeOnApex': (1, 1),
                                   'fallStartAltitude': (4, 4), 'detectedFallDistance': (8, 4),
                                   'detectedFallDamagePercentage': (12, 4)}),
        ('Velocity', 12, {'velocity': (0, 12)}),
        ('Teleport', 80, {'targetTransform': (0, 56), 'targetEntityId': (56, 4), 'delayEndTime': (64, 8),
                          'applied': (72, 1), 'searchBestSpawnPosition': (73, 1)}),
        ('PlayerSpawnPoint', 204, {'target': (0, 1), 'landingPads': (4, 200)}),
        ('Offset', 40, {'localOffset': (0, 12), 'worldOffset': (12, 12), 'orientationOffset': (24, 16)}),
        ('CurrentTransform', 56, {'transform': (0, 56)}),
    ]:
        t = types['keen::ecs::' + name]
        fields = {f['name']: (f['offset'], types[f['type']]['size']) for f in t['fields']}
        assert t['size'] == size and fields == expected, (name, t['size'], fields)
    spawn = {v['name']: v['value'] for v in types['keen::ecs::PlayerSpawnType']['values']}
    assert [spawn[k] for k in ('StartLocation', 'SavePoint', 'Base')] == [0, 1, 2]
    # Losing a required measurement holds its own rider gate only. Keep the executable untouched.
    for anchor, gate in [(TAPS[0], FALL), ('@queries/realm_count.layout', REALM), (REMOVE, TELEPORT)]:
        changed = dict(doc, symbols=doc['symbols'].copy())
        del changed['symbols'][anchor]
        _, _, held = Resolver(image, changed).run()
        assert {f for f in PINS if not held[f]} == {gate}, (anchor, gate)
    print(f"PASS {record['side']} {record['steam_build']} program sites, reflected layouts and three lost anchors")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--binaries', type=Path)
    parser.add_argument('--fptool', type=Path)
    args = parser.parse_args()
    if bool(args.binaries) != bool(args.fptool):
        parser.error('--binaries and --fptool must be supplied together')
    for side, builds in BUILDS.items():
        doc = definitions(side)
        for build, digest in builds.items():
            record = check_record(side, build, digest, doc)
            if args.binaries:
                filename = 'enshrouded_server.exe' if side == 'server' else 'enshrouded.exe'
                check_binary(args.binaries / f'{side}-{build}' / filename, record, doc, args.fptool)


if __name__ == '__main__':
    main()
