#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The two root loops and the recursive step must name the same function and node size."""
import copy
import json
import os
from pathlib import Path
import struct
import sys

root = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(root / 'tools/sigport'))
from peimg import Image
from sigdb_check import Resolver

parts = root / 'sigdb/symbols'
region = json.loads((parts / 'client.d/terrain-region.json').read_text())
for name, minimum in [('source', 2), ('other', 2), ('nodes', 2), ('count', 2), ('stride', 3), ('pool', 2)]:
    assert region['constants']['region/' + name]['min_votes'] == minimum
    assert sum(('{region/' + name + ':') in entry['find'][0]['pattern'] for entry in region['symbols'].values()) == minimum
assert set(region['constants']) == set().union(*(v['constants'] for v in region['features'].values()))
print('terrain region: independent source and node witnesses')
def copies(side):
    single = os.getenv(f'KILN_{side}_EXE', '')
    return [p for p in os.getenv(f'KILN_{side}_EXES', single).split(os.pathsep) if p]

servers = copies('SERVER')
for path in map(Path, sys.argv[1:] or copies('CLIENT') + servers):
    image = Image(path)
    symbols, values, features = Resolver(image, copy.deepcopy(region)).run()
    if 'server' in path.name.lower() or str(path) in servers or str(path) == os.getenv('KILN_SERVER_EXE'):
        assert not any(features.values())
        print(path.parent.name, 'no terrain observer or refresh')
        continue
    assert all(features.values()), (path, features, values)
    def resolve(part):
        return Resolver(image, json.loads((parts / part).read_text())).run()
    calls, _, _ = resolve('client.d/calls.json')
    render, _, _ = resolve('client.d/render-view.json')
    build, fields, _ = resolve('server.d/build.json')
    assert symbols['region/Process']['rva'] == calls['render/VeinProcess']['rva']
    mark = render['render/TerrainMarkDirty']['rva']
    assert all(symbols['region/' + k + 'Mark']['rva'] == mark for k in ('Box', 'All', 'Child'))
    assert values['region/origin']['value'] == fields['build/world.origin']['value']
    site = calls['build/VoxelMeshJob.RegionReadCall']['rva']
    assert image.img[site] == 0xe8
    assert site + 5 + struct.unpack_from('<i', image.img, site + 1)[0] == build['build/VoxelReadBatch']['rva']
    stride = values['region/stride']['value']
    assert stride in (0x68, 0x78)
    wrong = copy.deepcopy(region)
    child = wrong['symbols']['@region/Children']['find'][0]
    child['pattern'] = child['pattern'].replace('48 6B D0', '48 6B D1')
    _, _, drift = Resolver(image, wrong).run()
    assert drift['render.terrain_region'] and not drift['render.terrain_refresh']
    print(path.parent.name, 'regionRead, process, origin, three mark targets, passive on drift, stride', hex(stride))
