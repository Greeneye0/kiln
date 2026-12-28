#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""A second view of the world while it lives (render.second_view): where its numbers lie, read from the game's own code.

Without an exe: the shape of the definitions (each place has its witnesses, the feature names all of them, second_view.cpp asks
for nothing else). With one: the values on the build they were found on, that a server has none of it, and that one changed
instruction turns the whole off."""
import copy
import json
import os
import re
from pathlib import Path
import sys

root = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(root / 'tools/sigport'))
from peimg import Image
from sigdb_check import HOLE, Resolver
from sides import merged

parts = root / 'sigdb/symbols'
view = json.loads((parts / 'client.d/second-view.json').read_text())
feature = view['features']['render.second_view']
votes = {}
for name, entry in view['symbols'].items():
    for strategy in entry['find']:
        for m in HOLE.finditer(strategy['pattern']):
            votes[m[1]] = votes.get(m[1], 0) + 1
for name, c in view['constants'].items():
    assert name.startswith('second/') and votes.get(name, 0) >= c['min_votes'], (name, votes.get(name, 0))
assert set(view['constants']) == set(feature['constants']) and set(view['symbols']) <= set(feature['symbols'])
glue = Path(__file__).resolve().parents[1] / 'second_view.cpp'
if glue.exists():
    asked = set(re.findall(r'"(second/[a-z_.]+)"', glue.read_text()))
    assert asked == set(view['constants']), asked ^ set(view['constants'])
print(f"second view: {len(view['constants'])} places with their witnesses, one feature")

# kiln-game-value: client 27410447
KNOWN = {'second/asked.quality': 0x40, 'second/view.quality': 0x10, 'second/state.full': 0xb8, 'second/state.sizes': 0xa8, 'second/state.parity': 0x850,
         'second/state.scale': 0xc4, 'second/state.scale_step': 0xc8, 'second/state.mesher': 0x978,
         'second/scene.state': 0x40, 'second/mesher.ready': 0xc42c, 'second/tree.total': 0x110, 'second/tree.free': 0x10398, 'second/tree.factor': 0x10494,
         'second/scene.light': 0x54, 'second/input.camera': 0x38, 'second/input.focus': 0x298, 'second/focus.own': 0x18,
         'second/input.weather': 0x326, 'second/input.glass': 0x285, 'second/source.ready': 0x14, 'second/source.grid': 0x40}


def copies(side):
    single = os.getenv(f'KILN_{side}_EXE', '')
    return [p for p in os.getenv(f'KILN_{side}_EXES', single).split(os.pathsep) if p]


def needed(symbols):
    """The feature's symbols and what their patterns stand on (a scope, a call's target)."""
    need, last = set(feature['symbols']), 0
    while len(need) != last:
        last = len(need)
        for name in list(need):
            for f in symbols.get(name, {}).get('find', []):
                need.update([f['scope']['symbol']] if 'scope' in f else [])
                need.update(re.findall(r'\{([^}:]+):rel32\}', f.get('pattern', '')))
    # every witness of a named constant votes, whichever symbol holds it
    return need | {k for k, v in symbols.items() if any('{stages/' in f.get('pattern', '') for f in v.get('find', []))}


# Content has three independent lookups. Actor parts also use the basic instance operations.
content = json.loads((parts / 'client.d/view-content.json').read_text())
families = content['features']
objects, plants, actors = 'render.view_objects', 'render.view_plants', 'render.view_actors'
assert set(families) == {objects, plants, actors}
assert families[actors]['requires'] == [objects]
assert set(content['symbols']) <= {n for f in families.values() for n in f['symbols']}
assert not set(merged(parts / 'server.json')['features']).intersection(families)


def content_test(path, image, doc):
    # Include every voter for the shared layout constants, including scopes captured by another strategy.
    symbols = doc['symbols']
    need = {s for f in families.values() for s in f['symbols']}
    fields = {c for f in families.values() for c in f.get('constants', [])}
    voters = {s: {m[1] for f in entry['find'] for m in HOLE.finditer(f['pattern'])} for s, entry in symbols.items()}
    while True:
        before = len(need)
        targets = fields | (need - symbols.keys())
        need.update(s for s, holes in voters.items() if targets & holes)
        need.update(f['scope']['symbol'] for s in tuple(need) for f in symbols.get(s, {}).get('find', []) if 'scope' in f)
        if len(need) == before:
            break
    small = dict(symbols={k: v for k, v in symbols.items() if k in need},
                 constants={k: doc['constants'].get(k, {}) for k in fields}, features=families)
    found, values, on = Resolver(image, small).run()
    on[actors] &= on[objects]
    print(path.parent.name, 'content:', on)
    if '27410447' not in str(path):
        return
    assert all(on.values()), ([k for k in need if not found.get(k, {}).get('ok')], values)
    # kiln-game-value: client 27410447, instance, plant and pose layouts
    assert found['render/PlantZones']['rva'] == 0x113e20 and found['items/SetPlant']['rva'] == 0x113e40
    assert found['items/Visibility']['rva'] == 0xd9110
    for k, expected in {'visuals/inst.transform': 0x38, 'visuals/inst.model': 0x108, 'visuals/inst.unanimated': 0x13c,
                        'body/instance.blend_entries': 0x14c, 'body/instance.blend_count': 0x19c,
                        'outline/inst.binding': 0x130, 'anim/pose.count': 0xc, 'anim/pose.start': 8, 'anim/scene.entry_pose': 8}.items():
        assert values[k]['value'] == expected, (k, values[k])
    for name, lost in [('@items/Active', {objects, actors}), ('@items/Chunk', {plants}), ('@items/Joints', {actors}),
                       ('@items/RowStorage', {objects, actors}), ('@items/GenerationStorage', {objects, actors}),
                       ('@items/ActiveStorage', {objects, actors}), ('@items/JointStorage', {actors}),
                       ('@items/PlantStorage', {plants}), ('@items/MarkStorage', {plants}), ('@items/ChunkKind', {plants})]:
        wrong = copy.deepcopy(small)
        f = wrong['symbols'][name]['find'][0]
        f['pattern'] = 'CC ' + f['pattern'][3:]
        on = Resolver(image, wrong).run()[2]
        on[actors] &= on[objects]
        assert {f for f in families if not on[f]} == lost, (name, on)
    print(path.parent.name, 'content layout and ten independent mismatches OK')


servers = copies('SERVER')
for path in map(Path, sys.argv[1:] or copies('CLIENT') + servers):
    image = Image(path)
    server = 'server' in path.name.lower() or str(path) in servers
    doc = merged(parts / ('server.json' if server else 'client.json'))
    if server:
        assert 'render.second_view' not in doc['features']
        print(path.parent.name, 'a server has none of it')
        continue
    content_test(path, image, doc)
    assert all(r in doc['features'] for r in feature['requires'])
    keep = needed(doc['symbols'])
    alone = {k: v for k, v in feature.items() if k != 'requires'}
    small = {'symbols': {k: v for k, v in doc['symbols'].items() if k in keep},
             'constants': {k: doc['constants'][k] for k in feature['constants']}, 'features': {'render.second_view': alone}}
    symbols, values, features = Resolver(image, copy.deepcopy(small)).run()
    if not features['render.second_view']:  # an older game may have any part of it, and gets none
        gone = [k for k in feature['symbols'] if not symbols.get(k, {}).get('ok')] + [k for k in feature['constants'] if not values[k]['ok']]
        assert '27410447' not in str(path), gone
        print(path.parent.name, 'an older game: off,', len(gone), 'places not found')
        continue
    if '27410447' in str(path):
        assert {k: values[k]['value'] for k in KNOWN} == KNOWN, values
        assert symbols['render/ViewQuiet']['rva'] == 0xf6e90 and symbols['render/SceneQuiet']['rva'] == 0x10c9a0
    for name in view['symbols']:
        wrong = copy.deepcopy(small)
        for f in wrong['symbols'][name]['find']:
            first = f['pattern'].split()
            at = next(i for i, b in enumerate(first) if re.fullmatch('[0-9A-F]{2}', b))
            first[at] = '%02X' % (int(first[at], 16) ^ 0xff)
            f['pattern'] = ' '.join(first)
        assert not Resolver(image, wrong).run()[2]['render.second_view'], name
    print(path.parent.name, 'all places found, off as one when any of', len(view['symbols']), 'instructions changes')
