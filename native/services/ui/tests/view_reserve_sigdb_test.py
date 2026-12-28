#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Room for a second view of the world (limits.sceneViews): where the start-up numbers lie, read from the game's own code.

Without an exe: the shape of the definitions (each place has its witnesses, and the feature names all of them). With one: the
values on the build they were found on, that a server has none of it, and that one changed instruction turns the whole off."""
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
view = json.loads((parts / 'client.d/render-view.json').read_text())
feature = view['features']['render.scene_views']
for source in ('scene_memory.cpp', 'view_room.cpp'):
    glue = (Path(__file__).resolve().parents[1] / source).read_text()
    keys = set(re.findall(r'\bat\("([^"]+)"', glue))
    assert keys and keys <= set(feature['constants']), (source, keys - set(feature['constants']))
own = {k: v for k, v in view['constants'].items() if k.startswith('views/')}
votes = {}
for name, entry in view['symbols'].items():
    for strategy in entry['find']:
        for m in HOLE.finditer(strategy['pattern']):
            votes[m[1]] = votes.get(m[1], 0) + 1
for name, c in own.items():
    assert votes.get(name, 0) >= c['min_votes'], (name, votes.get(name, 0))
    assert name in feature['constants'], name
assert set(k for k in view['symbols'] if k.startswith('@views/')) <= set(feature['symbols'])
print(f'scene views: {len(own)} places with their witnesses, one feature')

# kiln-game-value: client 27410447
KNOWN = {'views/tasks_asked.queues': 0x20, 'views/tasks.queues': 0xc8, 'views/pool.used': 0x18, 'views/pool.made': 0x28, 'views/root.tasks': 0x148,
         'views/root.drawn_most': 0x16c90, 'views/root.drawn': 0x16c94, 'views/root.scenes': 0x16a08, 'views/scenes.made': 0x40, 'views/scene.root': 0x18,
         'views/view.scene': 0xa0, 'views/view_asked.parts': 4, 'views/fog_asked.tiles': 0x20, 'views/fog.tiles': 0x18, 'views/upscaler.fsr3': 1,
         'views/scenes.live': 0x58, 'views/memory.spilled': 0xb8, 'views/memory.count': 0xc8, 'views/memory.peak_count': 0xcc, 'views/memory.peak_bytes': 0xc0,
         'build/tlsf.spinlock': 0xf8, 'build/tlsf.is_frozen': 0x108,
         'views/scene.tree': 0xa80, 'build/tlsf.flags': 0x70, 'build/tlsf.heap': 8, 'build/heap.name_ptr': 8, 'build/heap.name_len': 0x10}


def copies(side):
    single = os.getenv(f'KILN_{side}_EXE', '')
    return [p for p in os.getenv(f'KILN_{side}_EXES', single).split(os.pathsep) if p]


servers = copies('SERVER')
for path in map(Path, sys.argv[1:] or copies('CLIENT') + servers):
    image = Image(path)
    server = 'server' in path.name.lower() or str(path) in servers
    doc = merged(parts / ('server.json' if server else 'client.json'))
    names = {'symbols': feature['symbols'], 'constants': feature['constants']}
    if server:
        assert 'render.scene_views' not in doc['features']
        print(path.parent.name, 'a server has none of it')
        continue
    keep = {k: v for k, v in doc['symbols'].items() if k in view['symbols'] or k in names['symbols'] or k.startswith(('@preview/RendererInit', 'stages/', 'upscale/client.'))}
    small = {'symbols': keep, 'constants': {k: doc['constants'][k] for k in names['constants']}, 'features': {'render.scene_views': feature}}
    symbols, values, features = Resolver(image, copy.deepcopy(small)).run()
    if not features['render.scene_views']:  # an older game may have any part of it, and gets none
        gone = {k: symbols.get(k) for k in feature['symbols'] if not symbols.get(k, {}).get('ok')}, {k: values[k] for k in feature['constants'] if not values[k]['ok']}
        assert '27410447' not in str(path), gone
        print(path.parent.name, 'an older game: off,', len(gone[0]), 'places and', len(gone[1]), 'numbers not found')
        continue
    found = {k: values[k]['value'] for k in KNOWN}
    if '27410447' in str(path):
        assert found == KNOWN, found
    assert symbols['views/GeneralTake']['rva'] == symbols['views/GeneralGive']['rva']
    for name in ('@views/DrawnCheck', '@views/FogTiles', '@views/TaskQueues', '@views/SceneTake', '@views/UpscalerKind',
                 '@views/PoolSpilled', '@views/GeneralGive', '@views/GeneralTake', '@views/PoolReturned', '@views/SceneTree', '@views/SceneLive'):
        wrong = copy.deepcopy(small)
        strategy = wrong['symbols'][name]['find'][0]
        strategy['pattern'] = strategy['pattern'].replace('{', 'CC {', 1)
        assert not Resolver(image, wrong).run()[2]['render.scene_views'], name
    print(path.parent.name, 'all places found, off as one when an instruction changes')
